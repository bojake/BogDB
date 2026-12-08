using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BogDb.Core.Main;
using BogDb.Core.Storage.Table;

namespace BogDb.Core.Storage;

internal sealed class GraphStore
{
    private readonly string _dbPath;
    private readonly string _graphDataPath;
    private readonly bool _inMemory;

    public GraphStore(string dbPath, bool inMemory)
    {
        _dbPath = dbPath;
        _inMemory = inMemory;
        _graphDataPath = Path.Combine(dbPath, "graph-data.bin");
    }

    private (Dictionary<string, NodeTableData> Nodes, Dictionary<string, RelTableData> Rels) ReadTables()
    {
        var nodes = new Dictionary<string, NodeTableData>(StringComparer.OrdinalIgnoreCase);
        var rels = new Dictionary<string, RelTableData>(StringComparer.OrdinalIgnoreCase);
        ColumnarTableSerializer.TryReadSnapshot(_graphDataPath, nodes, rels, out var position);
        GraphLogReader.ApplyLog(_dbPath, nodes, rels, long.MaxValue, position.StartIn(_dbPath));
        return (nodes, rels);
    }

    public IEnumerable<KeyValuePair<object, Dictionary<string, object>>> EnumerateNodes(string tableName)
    {
        if (!_inMemory && ReadTables().Nodes.TryGetValue(tableName, out var table))
            foreach (var row in table.EnumerateRows()) yield return row;
    }

    public IEnumerable<KeyValuePair<EdgeKey, Dictionary<string, object>>> EnumerateRels(string tableName)
    {
        if (!_inMemory && ReadTables().Rels.TryGetValue(tableName, out var table))
            foreach (var row in table.EnumerateRows()) yield return row;
    }

    public bool TryGetNodeByOffset(string tableName, long offset, out object nodeId, out Dictionary<string, object> props)
    {
        nodeId = string.Empty;
        props = new Dictionary<string, object>();

        if (_inMemory || offset < 0)
            return false;

        long idx = 0;
        foreach (var (id, properties) in EnumerateNodes(tableName))
        {
            if (idx == offset)
            {
                nodeId = id;
                props = properties;
                return true;
            }
            idx++;
        }
        return false;
    }

    public static void BuildSnapshotFile(string dbPath, string outputPath)
    {
        var graphDataPath = Path.Combine(dbPath, "graph-data.bin");

        var nodeTables = new Dictionary<string, NodeTableData>(StringComparer.OrdinalIgnoreCase);
        var relTables = new Dictionary<string, RelTableData>(StringComparer.OrdinalIgnoreCase);

        ColumnarTableSerializer.TryReadSnapshot(graphDataPath, nodeTables, relTables, out var position);
        GraphLogReader.ApplyLog(dbPath, nodeTables, relTables, long.MaxValue, position.StartIn(dbPath));

        DatabaseFiles.CreateDirectory(dbPath);
        ColumnarTableSerializer.WriteSnapshot(outputPath, nodeTables, relTables);
    }
}
