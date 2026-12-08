using System;
using System.Collections.Generic;
using System.Linq;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Distinct;

/// <summary>
/// Eliminates duplicate result rows using structural value equality rather than
/// string fingerprints, so DISTINCT preserves type-sensitive semantics and
/// nested value equality more faithfully.
/// C++ parity: distinct.h
/// </summary>
public sealed class PhysicalDistinct : PhysicalOperator
{
    internal int[] WildcardSlots { get; init; } = [];
    private readonly HashSet<DistinctKey> _seen = new(DistinctKeyComparer.Instance);

    public PhysicalDistinct(PhysicalOperator child, uint id)
        : base(PhysicalOperatorType.DISTINCT, child, id)
    {
    }

    internal override int UnionArmCount => Children[0].UnionArmCount;

    private YieldSchemaBuffer? _preparedRows;
    private Queue<Projection.PhysicalProjection.PreparedRow>? _preparedInputs;

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        if (rowLimit is 1 or ulong.MaxValue)
        {
            return Children[0].TryPrepareYieldSchema(context, rowLimit);
        }

        if (Children[0] is Projection.PhysicalProjection projection)
        {
            // Different known columns prove rows distinct. Only ties can require the
            // deferred expressions to determine how far a bounded DISTINCT reads.
            _preparedInputs = new();
            var partialKeys = new HashSet<DistinctKey>(DistinctKeyComparer.Instance);
            var fullKeys = new HashSet<DistinctKey>(DistinctKeyComparer.Instance);
            var undecided = new Queue<Projection.PhysicalProjection.PreparedRow>();
            while (projection.ReadForDiscovery(context, []) is { } candidate)
            {
                _preparedInputs.Enqueue(candidate);
                if (context.HasRequestedYieldColumns) break;
                partialKeys.Add(DistinctKey.FromContext(context, WildcardSlots));
                if ((ulong)partialKeys.Count >= rowLimit) break;

                undecided.Enqueue(candidate);
                if ((ulong)fullKeys.Count + (ulong)undecided.Count < rowLimit) continue;
                // The known keys give a lower bound. At this point the full keys could
                // reach the limit, so resolve the outstanding ties in input order.
                while (undecided.TryDequeue(out var row))
                {
                    context.RestoreState(row.Complete());
                    fullKeys.Add(DistinctKey.FromContext(context, WildcardSlots));
                }
                if ((ulong)fullKeys.Count >= rowLimit) break;
            }
            return true;
        }

        // A finite limit on distinct rows may consume a different number of inputs.
        // Run just enough comparisons to reach it and reuse the results when resumed.
        _preparedRows = new YieldSchemaBuffer(ReadDistinct);
        _preparedRows.ReadAhead(context, rowLimit);
        return true;
    }

    public override bool GetNextTuple(ExecutionContext context) =>
        _preparedRows?.ReadNext(context) ?? ReadDistinct(context);

    private bool ReadDistinct(ExecutionContext context)
    {
        while (ReadInput(context))
        {
            var key = DistinctKey.FromContext(context, WildcardSlots);
            if (_seen.Add(key))
                return true; // first occurrence — emit
            // duplicate — skip and pull next
        }
        return false;
    }

    private bool ReadInput(ExecutionContext context)
    {
        if (_preparedInputs == null || !_preparedInputs.TryDequeue(out var row)) return Children[0].GetNextTuple(context);
        context.RestoreState(row.Complete());
        return true;
    }

    private enum DistinctKeyKind : byte
    {
        ProjectionRow,
        NodeProperties,
        NodeIdOnly,
        Empty
    }

    private sealed class DistinctKey
    {
        public DistinctKeyKind Kind { get; }
        public string[] Names { get; }
        public object?[] Values { get; }

        private DistinctKey(DistinctKeyKind kind, string[] names, object?[] values)
        {
            Kind = kind;
            Names = names;
            Values = values;
        }

        public static DistinctKey FromContext(ExecutionContext context, int[] wildcardSlots)
        {
            if (context.CurrentProjectionRow != null)
            {
                var values = Array.ConvertAll(context.CurrentProjectionRow, TypeCoercionHelper.Normalize);
                // Expansion fills missing fields with null. Removing null entries from
                // wildcard keys preserves that equality even as later rows add fields.
                foreach (var slot in wildcardSlots)
                    values[slot] = YieldProjection.GroupKey(values[slot]);
                return new DistinctKey(DistinctKeyKind.ProjectionRow, [], values);
            }

            if (context.CurrentNodeProperties != null)
            {
                var ordered = context.CurrentNodeProperties
                    .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                    .ToArray();
                var names = ordered.Select(pair => pair.Key).ToArray();
                var values = ordered.Select(pair => TypeCoercionHelper.Normalize(pair.Value)).ToArray();
                return new DistinctKey(DistinctKeyKind.NodeProperties, names, values);
            }

            if (context.CurrentNodeId is not null)
            {
                return new DistinctKey(
                    DistinctKeyKind.NodeIdOnly,
                    Array.Empty<string>(),
                    new object?[] { TypeCoercionHelper.Normalize(context.CurrentNodeId) });
            }

            return new DistinctKey(DistinctKeyKind.Empty, Array.Empty<string>(), Array.Empty<object?>());
        }
    }

    private sealed class DistinctKeyComparer : IEqualityComparer<DistinctKey>
    {
        public static DistinctKeyComparer Instance { get; } = new();

        public bool Equals(DistinctKey? x, DistinctKey? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x is null || y is null || x.Kind != y.Kind)
                return false;
            if (x.Names.Length != y.Names.Length || x.Values.Length != y.Values.Length)
                return false;

            for (var i = 0; i < x.Names.Length; i++)
            {
                if (!string.Equals(x.Names[i], y.Names[i], StringComparison.Ordinal))
                    return false;
            }

            for (var i = 0; i < x.Values.Length; i++)
            {
                if (!StructuralValueComparer.AreEqual(x.Values[i], y.Values[i]))
                    return false;
            }

            return true;
        }

        public int GetHashCode(DistinctKey obj)
        {
            var hash = new HashCode();
            hash.Add((byte)obj.Kind);
            foreach (var name in obj.Names)
                hash.Add(name, StringComparer.Ordinal);
            foreach (var value in obj.Values)
                hash.Add(StructuralValueComparer.GetStructuralHashCode(value));
            return hash.ToHashCode();
        }
    }
}
