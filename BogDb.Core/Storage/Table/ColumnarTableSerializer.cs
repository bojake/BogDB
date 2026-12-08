using System;
using System.Collections.Generic;
using System.IO;
using BogDb.Core.Main;

namespace BogDb.Core.Storage.Table;

/// <summary>
/// Disk serializer for graph table snapshots in a column-major layout.
/// Format v1:
/// - int32 magic ('KZCS')
/// - int32 version
/// - node section
/// - rel section
///
/// Backward compatibility:
/// If magic/version are missing, falls back to the legacy row-major layout.
/// </summary>
internal static class ColumnarTableSerializer
{
    private const int Magic = 0x53435A4B; // 'KZCS'
    private const int Version = 2;

    // Optional trailer on v2 snapshots. Old snapshots start replay at byte zero.
    private const int ReplayPositionMagic = 0x504C4742;
    private const int SnapshotIdMagic = 0x44494742;
    internal readonly record struct ReplayPosition(Guid Generation, long Offset)
    {
        internal long WalOffset { get; init; }
        internal byte[]? Catalog { get; init; }
        internal Guid SnapshotId { get; init; }
        public long StartIn(string dbPath)
            => Offset > 0 && Transaction.WAL.ReadGeneration(dbPath) == Generation ? Offset : 0;
    }

    internal static bool IsCurrentSnapshot(string path, Guid expected)
    {
        if (!DatabaseFiles.Exists(path)) return expected == Guid.Empty;
        using var stream = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        if (stream.Length < 20 || reader.ReadInt32() != Magic || reader.ReadInt32() != Version)
            return expected == Guid.Empty;
        stream.Seek(-20, SeekOrigin.End);
        var candidate = new Guid(reader.ReadBytes(16));
        if (reader.ReadInt32() != SnapshotIdMagic) return expected == Guid.Empty;
        if (expected != Guid.Empty) return candidate == expected;

        // A trailerless v2 relationship value can end with the footer marker.
        // Only in this ambiguous case, walk the sections to locate the trailer.
        stream.Position = 8;
        return ReadColumnarSnapshot(reader, Version, new(), new()).SnapshotId == Guid.Empty;
    }

    public static void WriteSnapshot(
        string outputPath,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables,
        ReplayPosition replayPosition = default)
    {
        using var stream = DatabaseFiles.Open(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read);
        using var writer = new BinaryWriter(stream);

        writer.Write(Magic);
        writer.Write(Version);

        WriteNodeSection(writer, nodeTables);
        WriteRelSection(writer, relTables);
        if (replayPosition.Offset > 0 || replayPosition.Catalog != null)
        {
            writer.Write(ReplayPositionMagic);
            writer.Write(replayPosition.Generation.ToByteArray());
            writer.Write(replayPosition.Offset);
            if (replayPosition.Catalog is { } catalog)
            {
                writer.Write(replayPosition.WalOffset);
                writer.Write(catalog.Length);
                writer.Write(catalog);
                writer.Write(replayPosition.SnapshotId.ToByteArray());
                writer.Write(SnapshotIdMagic);
            }
        }
        writer.Flush();
        stream.Flush(flushToDisk: true);
    }

    public static bool TryReadSnapshot(
        string inputPath,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables)
        => TryReadSnapshot(inputPath, nodeTables, relTables, out _);

    public static bool TryReadSnapshot(
        string inputPath,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables,
        out ReplayPosition replayPosition)
    {
        replayPosition = default;
        if (!DatabaseFiles.Exists(inputPath))
            return false;

        nodeTables.Clear();
        relTables.Clear();

        using var stream = DatabaseFiles.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new BinaryReader(stream);
        try
        {
            if (reader.ReadInt32() == Magic)
            {
                int version = reader.ReadInt32();
                if (version is < 1 or > Version)
                    throw new InvalidDataException($"Unknown graph snapshot version {version}.");
                replayPosition = ReadColumnarSnapshot(reader, version, nodeTables, relTables);
            }
            else
            {
                stream.Position = 0;
                ReadLegacySnapshot(reader, nodeTables, relTables);
            }
            return true;
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Incomplete graph checkpoint.", ex);
        }
    }

    private static void WriteNodeSection(BinaryWriter writer, Dictionary<string, NodeTableData> nodeTables)
    {
        writer.Write(nodeTables.Count);
        foreach (var (tableName, table) in nodeTables)
        {
            writer.Write(tableName);
            var rows = new List<KeyValuePair<object, Dictionary<string, object>>>(table.EnumerateRows());
            writer.Write(rows.Count);

            var propNames = CollectPropertyNames(rows);
            writer.Write(propNames.Count);
            foreach (var prop in propNames)
                writer.Write(prop);

            // ID column
            foreach (var (id, _) in rows)
                GraphDataSerializer.WriteValue(writer, id);

            // Property columns
            foreach (var propName in propNames)
            {
                foreach (var (_, props) in rows)
                {
                    if (props.TryGetValue(propName, out var value) && value is not null)
                    {
                        writer.Write(true);
                        GraphDataSerializer.WriteValue(writer, value);
                    }
                    else
                    {
                        writer.Write(false);
                    }
                }
            }
        }
    }

    private static void WriteRelSection(BinaryWriter writer, Dictionary<string, RelTableData> relTables)
    {
        writer.Write(relTables.Count);
        foreach (var (tableName, table) in relTables)
        {
            writer.Write(tableName);
            writer.Write(table.FromTableName);
            writer.Write(table.ToTableName);
            var rows = new List<KeyValuePair<EdgeKey, Dictionary<string, object>>>(table.EnumerateRows());
            writer.Write(rows.Count);

            var propNames = CollectRelPropertyNames(rows);
            writer.Write(propNames.Count);
            foreach (var prop in propNames)
                writer.Write(prop);

            // Endpoint columns
            foreach (var (edge, _) in rows)
            {
                GraphDataSerializer.WriteValue(writer, edge.From);
                GraphDataSerializer.WriteValue(writer, edge.To);
            }

            // Property columns
            foreach (var propName in propNames)
            {
                foreach (var (_, props) in rows)
                {
                    if (props.TryGetValue(propName, out var value) && value is not null)
                    {
                        writer.Write(true);
                        GraphDataSerializer.WriteValue(writer, value);
                    }
                    else
                    {
                        writer.Write(false);
                    }
                }
            }
        }
    }

    private static ReplayPosition ReadColumnarSnapshot(BinaryReader reader, int version,
        Dictionary<string, NodeTableData> nodeTables, Dictionary<string, RelTableData> relTables)
    {
        var stream = reader.BaseStream;
        ReplayPosition replayPosition = default;
        var nodeTableCount = reader.ReadInt32();
        if (nodeTableCount < 0) throw new InvalidDataException("Invalid node table count.");
        for (var i = 0; i < nodeTableCount; i++)
        {
            var tableName = reader.ReadString();
            var rowCount = reader.ReadInt32();
            var numProps = reader.ReadInt32();
            var propNames = new string[numProps];
            for (var p = 0; p < numProps; p++)
                propNames[p] = reader.ReadString();

            var ids = new object[rowCount];
            for (var r = 0; r < rowCount; r++)
                ids[r] = GraphDataSerializer.ReadValue(reader) ?? Guid.NewGuid().ToString();

            var columns = new object?[numProps][];
            for (var p = 0; p < numProps; p++)
            {
                columns[p] = new object?[rowCount];
                for (var r = 0; r < rowCount; r++)
                {
                    var hasValue = reader.ReadBoolean();
                    columns[p][r] = hasValue ? GraphDataSerializer.ReadValue(reader) : null;
                }
            }

            var table = new NodeTableData();
            for (var r = 0; r < rowCount; r++)
            {
                var props = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (var p = 0; p < numProps; p++)
                {
                    var value = columns[p][r];
                    if (value is not null)
                        props[propNames[p]] = value;
                }
                table.Upsert(ids[r], props);
            }
            nodeTables[tableName] = table;
        }

        var relTableCount = reader.ReadInt32();
        if (relTableCount < 0) throw new InvalidDataException("Invalid relationship table count.");
        for (var i = 0; i < relTableCount; i++)
        {
            var tableName = reader.ReadString();
            var fromTable = version >= 2 ? reader.ReadString() : string.Empty;
            var toTable = version >= 2 ? reader.ReadString() : string.Empty;
            var rowCount = reader.ReadInt32();
            var numProps = reader.ReadInt32();
            var propNames = new string[numProps];
            for (var p = 0; p < numProps; p++)
                propNames[p] = reader.ReadString();

            var edges = new EdgeKey[rowCount];
            for (var r = 0; r < rowCount; r++)
            {
                var from = GraphDataSerializer.ReadValue(reader) ?? Guid.NewGuid().ToString();
                var to = GraphDataSerializer.ReadValue(reader) ?? Guid.NewGuid().ToString();
                edges[r] = new EdgeKey(from, to);
            }

            var columns = new object?[numProps][];
            for (var p = 0; p < numProps; p++)
            {
                columns[p] = new object?[rowCount];
                for (var r = 0; r < rowCount; r++)
                {
                    var hasValue = reader.ReadBoolean();
                    columns[p][r] = hasValue ? GraphDataSerializer.ReadValue(reader) : null;
                }
            }

            var table = new RelTableData(fromTable, toTable);
            for (var r = 0; r < rowCount; r++)
            {
                var props = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                for (var p = 0; p < numProps; p++)
                {
                    var value = columns[p][r];
                    if (value is not null)
                        props[propNames[p]] = value;
                }
                table.Insert(edges[r], props);
            }
            relTables[tableName] = table;
        }

        if (stream.Position < stream.Length)
        {
            if (reader.ReadInt32() != ReplayPositionMagic) throw new InvalidDataException("Invalid checkpoint trailer.");
            replayPosition = new ReplayPosition(new Guid(reader.ReadBytes(16)), reader.ReadInt64());
            if (stream.Position < stream.Length)
            {
                long walOffset = reader.ReadInt64();
                int length = reader.ReadInt32();
                if (length < 0 || length != stream.Length - stream.Position - 20)
                    throw new InvalidDataException("Invalid checkpoint catalog length.");
                replayPosition = replayPosition with
                {
                    WalOffset = walOffset,
                    Catalog = reader.ReadBytes(length),
                    SnapshotId = new Guid(reader.ReadBytes(16))
                };
                if (reader.ReadInt32() != SnapshotIdMagic) throw new InvalidDataException("Invalid checkpoint footer.");
            }
        }
        return replayPosition;
    }

    private static void ReadLegacySnapshot(BinaryReader reader, Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables)
    {
        var nodeTableCount = reader.ReadInt32();
        if (nodeTableCount < 0) throw new InvalidDataException("Invalid node table count.");
        for (var i = 0; i < nodeTableCount; i++)
        {
            var tableName = reader.ReadString();
            var rowCount = reader.ReadInt32();
            var table = new NodeTableData();
            for (var row = 0; row < rowCount; row++)
            {
                var id = GraphDataSerializer.ReadValue(reader) ?? Guid.NewGuid().ToString();
                table.Upsert(id, GraphDataSerializer.ReadProperties(reader));
            }
            nodeTables[tableName] = table;
        }

        var relTableCount = reader.ReadInt32();
        if (relTableCount < 0) throw new InvalidDataException("Invalid relationship table count.");
        for (var i = 0; i < relTableCount; i++)
        {
            var tableName = reader.ReadString();
            var rowCount = reader.ReadInt32();
            var table = new RelTableData();
            for (var row = 0; row < rowCount; row++)
            {
                var from = GraphDataSerializer.ReadValue(reader) ?? Guid.NewGuid().ToString();
                var to = GraphDataSerializer.ReadValue(reader) ?? Guid.NewGuid().ToString();
                table.Insert(new EdgeKey(from, to), GraphDataSerializer.ReadProperties(reader));
            }
            relTables[tableName] = table;
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Unexpected bytes after legacy graph snapshot.");
    }

    private static List<string> CollectPropertyNames(List<KeyValuePair<object, Dictionary<string, object>>> rows)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, props) in rows)
        {
            foreach (var key in props.Keys)
            {
                if (seen.Add(key))
                    names.Add(key);
            }
        }
        return names;
    }

    private static List<string> CollectRelPropertyNames(List<KeyValuePair<EdgeKey, Dictionary<string, object>>> rows)
    {
        var names = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, props) in rows)
        {
            foreach (var key in props.Keys)
            {
                if (seen.Add(key))
                    names.Add(key);
            }
        }
        return names;
    }
}
