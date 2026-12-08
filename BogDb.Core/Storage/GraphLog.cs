using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using BogDb.Core.Main;
using BogDb.Core.Transaction;

namespace BogDb.Core.Storage;

internal sealed class GraphLogWriter : IDisposable
{
    private const int PageSize = 4096;
    private readonly string _logPath;
    private readonly WAL _wal;
    private readonly bool _inMemory;
    private readonly bool _readOnly;
    private readonly object _lock = new object();
    private FileStream? _stream;
    private BinaryWriter? _writer;

    public GraphLogWriter(string dbPath, WAL wal, bool inMemory, bool readOnly = false)
    {
        _inMemory = inMemory;
        _readOnly = readOnly;
        _wal = wal;
        _logPath = Path.Combine(dbPath, "graph-log.bin");

        if (_inMemory || _readOnly) return;

        DatabaseFiles.CreateDirectory(dbPath);
        _stream = DatabaseFiles.Open(_logPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        _stream.Seek(0, SeekOrigin.End);
        _writer = new BinaryWriter(_stream, Encoding.UTF8, leaveOpen: true);
    }

    public void AppendNode(string tableName, object id, Dictionary<string, object> props)
    {
        AppendRecord(GraphLogRecordType.NodeUpsert, tableName, id, null, props);
    }

    public void AppendNodeDelete(string tableName, object id)
    {
        AppendRecord(GraphLogRecordType.NodeDelete, tableName, id, null, props: null);
    }

    public void AppendRel(string tableName, object fromId, object toId, Dictionary<string, object> props)
    {
        AppendRecord(GraphLogRecordType.RelUpsert, tableName, fromId, toId, props);
    }

    public void AppendRelInsert(string tableName, object fromId, object toId, Dictionary<string, object> props)
    {
        AppendRecord(GraphLogRecordType.RelInsert, tableName, fromId, toId, props);
    }

    public void AppendRelDelete(string tableName, object fromId, object toId)
    {
        AppendRecord(GraphLogRecordType.RelDelete, tableName, fromId, toId, props: null);
    }

    internal bool IsEnabled => _writer != null;

    public void AppendEdgeChange(string tableName, EdgeKey key, int ordinal, Dictionary<string, object>? properties)
    {
        var type = properties == null ? GraphLogRecordType.RelDeleteAt : GraphLogRecordType.RelReplaceAt;
        AppendRecord(type, tableName, key.From, key.To, properties, ordinal);
    }

    internal void AppendSchemaChange(GraphLogRecordType type, string table, string name, Dictionary<string, object>? arguments = null)
        => AppendRecord(type, table, name, null, arguments);

    public void Clear()
    {
        if (_inMemory || _readOnly || _stream == null) return;
        lock (_lock)
        {
            _stream.SetLength(0);
            _stream.Seek(0, SeekOrigin.Begin);
            _stream.Flush(true);
        }
    }

    public ulong GetFileSize()
    {
        if (_inMemory || _stream == null)
            return 0;

        lock (_lock)
        {
            return checked((ulong)_stream.Length);
        }
    }

    public void Truncate(ulong length)
    {
        if (_inMemory || _readOnly || _stream == null) return;

        lock (_lock)
        {
            _stream.SetLength(checked((long)length));
            _stream.Seek(0, SeekOrigin.End);
            _stream.Flush(true);
        }
    }

    private void AppendRecord(GraphLogRecordType recordType, string tableName, object id, object? id2, Dictionary<string, object>? props, int edgeOrdinal = 0)
    {
        if (_inMemory || _readOnly || _stream == null || _writer == null) return;

        lock (_lock)
        {
            var startOffset = _stream.Position;

            GraphLogFormat.WriteRecord(_writer, recordType, tableName, id, id2, props, edgeOrdinal);
            _writer.Flush();
            _stream.Flush(true);

            var endOffset = _stream.Position;
            LogTouchedPages(startOffset, endOffset);
        }
    }

    private void LogTouchedPages(long startOffset, long endOffset)
    {
        if (_stream == null) return;

        var startPage = (int)(startOffset / PageSize);
        var endPage = (int)((endOffset - 1) / PageSize);

        var originalPos = _stream.Position;
        for (var page = startPage; page <= endPage; page++)
        {
            var buffer = new byte[PageSize];
            _stream.Seek(page * PageSize, SeekOrigin.Begin);
            var read = _stream.Read(buffer, 0, buffer.Length);
            if (read < buffer.Length)
            {
                Array.Clear(buffer, read, buffer.Length - read);
            }
            _wal.LogPageUpdateWithData(_logPath, (ulong)page, buffer, PageSize);
        }
        _stream.Seek(originalPos, SeekOrigin.Begin);
    }

    public void Dispose()
    {
        _writer?.Dispose();
        _stream?.Dispose();
    }
}

internal static class GraphLogReader
{
    public static void ApplyLog(string dbPath, Dictionary<string, NodeTableData> nodeTables, Dictionary<string, RelTableData> relTables)
    {
        ApplyLog(dbPath, nodeTables, relTables, long.MaxValue);
    }

    public static long ApplyLog(
        string dbPath,
        Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables,
        long maxOffset, long startOffset = 0, Catalog.Catalog? catalog = null)
    {
        return ReadRange(dbPath, startOffset, maxOffset, record => ApplyRecord(record, nodeTables, relTables, catalog));
    }

    internal static void ApplyRecord(GraphLogRecord record, Dictionary<string, NodeTableData> nodeTables,
        Dictionary<string, RelTableData> relTables, Catalog.Catalog? catalog)
    {
        if (record.Type == GraphLogRecordType.RenameTable && catalog?.ContainsTable(null, record.TableName) == true &&
            !catalog.ContainsTable(null, (string)record.Id))
            catalog.RenameTableEntry(Transaction.Transaction.DUMMY_TRANSACTION, record.TableName, (string)record.Id);
        GraphLogFormat.Apply(record, nodeTables, relTables);
    }

    internal static long ReadRange(string dbPath, long startOffset, long maxOffset, Action<GraphLogRecord> apply)
    {
        return ReadRange(dbPath, startOffset, maxOffset, (record, _, _) => apply(record));
    }

    internal static long ReadRange(string dbPath, long startOffset, long maxOffset, Action<GraphLogRecord, long, long> apply)
    {
        var logPath = Path.Combine(dbPath, "graph-log.bin");
        if (!DatabaseFiles.Exists(logPath)) return startOffset;

        using var stream = DatabaseFiles.Open(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.Length == 0 || maxOffset <= 0) return startOffset;

        stream.Position = startOffset;
        var readLimit = Math.Min(stream.Length, maxOffset);

        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        while (stream.Position < readLimit)
        {
            long begin = stream.Position;
            if (!GraphLogFormat.TryReadRecord(reader, out var record)) break;
            apply(record, begin, stream.Position);
        }
        return stream.Position;
    }
}
