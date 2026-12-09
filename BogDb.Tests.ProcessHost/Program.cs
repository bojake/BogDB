using System.Text.Json;
using BogDb.Core.Main;

if (args.Length == 0)
{
    Console.Error.WriteLine("No command provided.");
    return 1;
}

try
{
    switch (args[0])
    {
        case "exit-after-schemaless-write":
        case "exit-after-alter":
        {
            var db = BogDatabase.Open(args[1]);
            var conn = new BogConnection(db);
            Directory.CreateDirectory(Path.Combine(args[1], args[2]));
            if (args[0] == "exit-after-schemaless-write")
                conn.UpsertNodeById("Loose", "extra", new() { ["id"] = "extra" });
            foreach (var query in args.Skip(3))
            {
                var result = conn.Query(query);
                if (!result.IsSuccess) throw new InvalidOperationException(result.ErrorMessage);
            }
            Environment.Exit(0);
            return 0;
        }
        case "exit-during-catalog-checkpoint":
        case "exit-after-stale-commit":
        case "exit-after-stale-write":
        {
            var db = BogDatabase.Open(args[1]);
            void Replace()
            {
                Directory.Move(args[1], args[2]);
                Directory.Move(args[3], args[1]);
            }
            if (args[0] == "exit-during-catalog-checkpoint")
            {
                db.Catalog.CreateTableEntry(BogDb.Core.Transaction.Transaction.DUMMY_TRANSACTION,
                    new CrashDuringSerialization(() => { Replace(); Environment.Exit(0); }));
                db.Checkpoint();
                throw new InvalidOperationException("Checkpoint never serialized the catalog entry.");
            }
            var conn = new BogConnection(db);
            if (args[0] == "exit-after-stale-commit")
            {
                conn.BeginWriteTransaction();
                var staged = conn.Query("CREATE (:P {id:99})");
                if (!staged.IsSuccess) throw new InvalidOperationException(staged.ErrorMessage);
                Replace();
                try { conn.Commit(); }
                catch (IOException ex) when (ex.Message.Contains("moved or replaced"))
                {
                    Environment.Exit(0);
                }
                throw new InvalidOperationException("Stale transaction committed.");
            }
            Replace();
            var write = conn.Query("CREATE (:P {id:99})");
            if (write.IsSuccess || !write.ErrorMessage.Contains("moved or replaced"))
                throw new InvalidOperationException($"Unexpected write result: {write.ErrorMessage}");
            Environment.Exit(0);
            return 0;
        }
        case "replace-sequence-directory-and-exit":
        case "advance-sequence-and-exit":
        {
            var path = args[1];
            if (args.Length == 4)
            {
                Environment.CurrentDirectory = Path.GetDirectoryName(path)!;
                path = Path.GetFileName(path);
            }
            var db = BogDatabase.Open(path);
            var writer = new BogConnection(db);
            writer.BeginWriteTransaction();
            var pending = writer.Query("CREATE (:Pending {id:1})");
            if (!pending.IsSuccess) throw new InvalidOperationException(pending.ErrorMessage);
            if (args.Length == 4) Environment.CurrentDirectory = args[3];
            if (args[0] == "replace-sequence-directory-and-exit")
            {
                try { Directory.Move(path, args[3]); }
                catch (IOException) when (OperatingSystem.IsWindows())
                {
                    // Windows can pin the directory via the open lock file.
                    Console.WriteLine("rename denied");
                    return 0;
                }
                Directory.CreateSymbolicLink(path, args[4]);
                var failed = new BogConnection(db).Query(args[2]);
                if (failed.IsSuccess || !failed.ErrorMessage.Contains("moved or replaced"))
                    throw new InvalidOperationException($"Unexpected sequence result: {failed.ErrorMessage}");
                Console.WriteLine("advance rejected");
                Environment.Exit(0);
            }
            if (args.Length == 5)
            {
                Directory.Delete(args[3]);
                Directory.CreateSymbolicLink(args[3], args[4]);
            }
            var issuer = new BogConnection(db);
            var result = issuer.Query(args[2]);
            if (!result.IsSuccess) throw new InvalidOperationException(result.ErrorMessage);
            Console.WriteLine(result.GetNext().GetValue(0));
            // Exit with the unrelated write transaction still open, bypassing Dispose/checkpoint.
            Environment.Exit(0);
            return 0;
        }
        case "writer-hold":
            return await RunWriterHoldAsync(args);
        case "readonly-query":
            return await RunReadOnlyQueryAsync(args);
        default:
            Console.Error.WriteLine($"Unknown command '{args[0]}'.");
            return 1;
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.ToString());
    return 1;
}

static async Task<int> RunWriterHoldAsync(string[] args)
{
    if (args.Length < 4)
        throw new ArgumentException("writer-hold requires: <dbPath> <readyFile> <releaseFile>");

    var dbPath = args[1];
    var readyFile = args[2];
    var releaseFile = args[3];

    using var db = BogDatabase.Open(dbPath);
    using var _ = new BogConnection(db);

    Directory.CreateDirectory(Path.GetDirectoryName(readyFile)!);
    await File.WriteAllTextAsync(readyFile, "ready");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    while (!File.Exists(releaseFile))
    {
        if (sw.ElapsedMilliseconds > 30000)
            throw new TimeoutException($"Timed out waiting for release file '{releaseFile}'.");

        await Task.Delay(100);
    }

    return 0;
}

static async Task<int> RunReadOnlyQueryAsync(string[] args)
{
    if (args.Length < 4)
        throw new ArgumentException("readonly-query requires: <dbPath> <resultFile> <readCommittedRecoveryState>");

    var dbPath = args[1];
    var resultFile = args[2];
    var readCommittedRecoveryState = bool.Parse(args[3]);
    var options = new BogDatabaseOptions()
        .WithReadOnly()
        .WithReadCommittedRecoveryState(readCommittedRecoveryState);

    using var db = BogDatabase.Open(dbPath, options);
    using var conn = new BogConnection(db);
    var result = conn.Query("MATCH (p:Person) RETURN p.id AS id, p.name AS name ORDER BY id");
    if (!result.IsSuccess)
        throw new InvalidOperationException(result.ErrorMessage);

    var rows = new List<Dictionary<string, object?>>();
    while (result.HasNext())
    {
        var row = result.GetNext().GetAsDictionary();
        rows.Add(new Dictionary<string, object?>(row, StringComparer.Ordinal));
    }

    Directory.CreateDirectory(Path.GetDirectoryName(resultFile)!);
    await File.WriteAllTextAsync(resultFile, JsonSerializer.Serialize(new
    {
        Columns = result.ColumnNames.ToArray(),
        Rows = rows,
    }));

    return 0;
}
internal sealed class CrashDuringSerialization(Action interrupt)
    : BogDb.Core.Catalog.TableCatalogEntry(BogDb.Core.Catalog.CatalogEntryType.NODE_TABLE_ENTRY, "crash_marker")
{
    public override BogDb.Core.Common.TableType GetTableType() => BogDb.Core.Common.TableType.NODE;
    public override BogDb.Core.Catalog.TableCatalogEntry Copy() => new BogDb.Core.Catalog.NodeTableCatalogEntry(Name, 0);
    public override void Serialize(BinaryWriter writer) => interrupt();
}
