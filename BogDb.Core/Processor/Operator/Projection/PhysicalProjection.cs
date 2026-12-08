using System.Collections.Generic;
using BogDb.Core.Binder;
using BogDb.Core.Common;

namespace BogDb.Core.Processor.Operator.Projection;

public sealed class PhysicalProjection : PhysicalOperator
{
    private readonly IReadOnlyList<BoundProjectionItem> _projectionItems;

    private readonly (string Source, string Target)[] _graphAliases;

    public PhysicalProjection(IReadOnlyList<BoundProjectionItem> projectionItems, PhysicalOperator child, uint id)
        : base(PhysicalOperatorType.PROJECTION, child, id)
    {
        _projectionItems = projectionItems;
        _graphAliases = projectionItems.Where(item => item.Expression is VariableExpression { IsGraphEntity: true } v &&
            v.VariableName != item.ColumnName).Select(item => (((VariableExpression)item.Expression).VariableName, item.ColumnName)).ToArray();
    }

    private YieldSchemaBuffer? _preparedInput;

    internal override bool TryPrepareYieldSchema(ExecutionContext context, ulong rowLimit)
    {
        _preparedInput = YieldSchemaBuffer.PrepareInput(Children[0], context, rowLimit);
        return true;
    }

    private bool ReadInput(ExecutionContext context) =>
        _preparedInput?.ReadNext(context) ?? Children[0].GetNextTuple(context);

    private object? EvaluateItem(int i, ExecutionContext context) =>
        TypeCoercionHelper.Normalize(ExpressionExecutionHelper.Evaluate(_projectionItems[i].Expression, context));

    public override bool GetNextTuple(ExecutionContext context)
    {
        if (!ReadInput(context)) return false;
        var values = new object?[_projectionItems.Count];
        for (int i = 0; i < values.Length; i++) values[i] = EvaluateItem(i, context);
        BindRow(context, values);
        return true;
    }

    // Discovery needs imports and inexpensive comparison keys. Keep the original input for
    // every other expression so resuming the row evaluates it once, in its original scope.
    internal PreparedRow? ReadForDiscovery(ExecutionContext context, IReadOnlyCollection<string> required)
    {
        if (!ReadInput(context)) return null;
        var input = context.CaptureState();
        var values = new object?[_projectionItems.Count];
        var deferred = new List<int>();
        for (int i = 0; i < values.Length; i++)
        {
            var item = _projectionItems[i];
            if (required.Contains(item.ColumnName) || item.Expression is LiteralExpression ||
                item.Expression is VariableExpression and not DynamicYieldField)
                values[i] = EvaluateItem(i, context);
            else
                deferred.Add(i);
        }
        BindRow(context, values);
        var preview = context.CaptureState();
        return new PreparedRow(preview, deferred.Count == 0 ? null : () =>
        {
            context.RestoreState(input);
            foreach (int i in deferred) values[i] = EvaluateItem(i, context);
            BindRow(context, values);
            return context.CaptureState();
        });
    }

    internal sealed class PreparedRow(ExecutionState preview, Func<ExecutionState>? finish)
    {
        internal ExecutionState Preview => preview;
        private ExecutionState? _completed;
        internal ExecutionState Complete() => _completed ??= finish?.Invoke() ?? preview;
    }

    private void BindRow(ExecutionContext context, object?[] values)
    {
        context.CurrentScalarBindings ??= new Dictionary<string, object?>(StringComparer.Ordinal);
        // All expressions in a projection read the same input bindings.
        for (var i = 0; i < _projectionItems.Count; i++)
            context.CurrentScalarBindings[_projectionItems[i].ColumnName] = values[i];

        context.ProjectGraphAliases(_graphAliases);
        for (var i = 0; i < _projectionItems.Count; i++)
        {
            var item = _projectionItems[i];
            if (item.Expression is VariableExpression { IsGraphEntity: true }) continue;
            context.BindProjectedEntity(item.ColumnName, values[i]);
        }
        context.CurrentProjectionRow = values;
    }
}
