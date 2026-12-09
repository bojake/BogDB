using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using BogDb.Core.Catalog;
using BogDb.Core.Common;
using BogDb.Core.Main;
using BogDb.Core.Storage;
using BogDb.Core.Storage.Table;
using BogDb.Core.Transaction;
using Xunit;

namespace BogDb.Tests.Main;

public sealed class BogDatabaseOptionsTests
{
    [Fact]
    public void CreateInMemory_WithOptions_AppliesBufferManagerLimits()
    {
        var options = new BogDatabaseOptions()
            .WithBufferPoolSizeBytes(8 * 4096)
            .WithMaxMappedDatabaseSizeBytes(64 * 4096);

        using var db = BogDatabase.CreateInMemory(options);

        Assert.Equal(8 * 4096, db.Options.BufferPoolSizeBytes);
        Assert.Equal(64 * 4096, db.Options.MaxMappedDatabaseSizeBytes);
        Assert.Equal(8 * 4096, db.BufferManager.MemoryLimit);
    }

    [Fact]
    public void Open_WithOptions_ClonesOptionsForLiveDatabase()
    {
        var options = new BogDatabaseOptions()
            .WithBufferPoolSizeBytes(16 * 4096)
            .WithMaxMappedDatabaseSizeBytes(128 * 4096)
            .WithReadOnly()
            .WithReadCommittedRecoveryState();

        using var db = BogDatabase.Open(":memory:", options);
        options.WithBufferPoolSizeBytes(32 * 4096);
        options.WithReadOnly(false);

        Assert.Equal(16 * 4096, db.Options.BufferPoolSizeBytes);
        Assert.Equal(16 * 4096, db.BufferManager.MemoryLimit);
        Assert.True(db.Options.ReadOnly);
        Assert.True(db.Options.ReadCommittedRecoveryState);
    }

    [Fact]
    public void Open_ThrowsDatabaseBusyException_WhenDatabaseAlreadyOpen()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_open_lock_{Guid.NewGuid()}");
        Directory.CreateDirectory(dbPath);

        try
        {
            using var first = BogDatabase.Open(dbPath);

            var ex = Assert.Throws<DatabaseBusyException>(() => BogDatabase.Open(dbPath));

            Assert.Equal(dbPath, ex.DatabasePath);
            Assert.Contains("currently in use by another writer", ex.Message);
        }
        finally
        {
            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Open_ReadOnly_AllowsConcurrentOpenWithWriter()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_readonly_open_{Guid.NewGuid()}");

        try
        {
            using (var seedDb = BogDatabase.Open(dbPath))
            using (var seedConn = new BogConnection(seedDb))
            {
                seedConn.BeginWriteTransaction();
                seedConn.EnsureNodeTable("Person", new System.Collections.Generic.Dictionary<string, BogDb.Core.Common.LogicalTypeID>
                {
                    ["id"] = BogDb.Core.Common.LogicalTypeID.STRING,
                    ["name"] = BogDb.Core.Common.LogicalTypeID.STRING
                });
                seedConn.UpsertNodeById("Person", "p1", new System.Collections.Generic.Dictionary<string, object>
                {
                    ["id"] = "p1",
                    ["name"] = "Ada"
                });
                seedConn.Commit();

                using var readOnlyDb = BogDatabase.Open(dbPath, new BogDatabaseOptions().WithReadOnly());
                using var readOnlyConn = new BogConnection(readOnlyDb);

                var result = readOnlyConn.Query("MATCH (p:Person) RETURN p.id AS id, p.name AS name");
                Assert.True(result.IsSuccess, result.ErrorMessage);
                Assert.True(result.HasNext());
                var row = result.GetNext();
                Assert.Equal("p1", row.GetString(0));
                Assert.Equal("Ada", row.GetString(1));
                Assert.True(readOnlyDb.IsReadOnly);
            }
        }
        finally
        {
            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public void Open_ReadOnly_CanOptionallyIncludeCommittedRecoveryState()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_readonly_recovery_{Guid.NewGuid()}");
        BogDatabase? db = null;

        try
        {
            db = BogDatabase.Open(dbPath);
            using var conn = new BogConnection(db);

            conn.BeginWriteTransaction();
            conn.EnsureNodeTable("Person", new Dictionary<string, LogicalTypeID>
            {
                ["id"] = LogicalTypeID.STRING,
                ["name"] = LogicalTypeID.STRING
            });
            conn.CommitSchemaOnly();

            var committedTx = db.TransactionManager.BeginTransaction(conn.ClientContext, TransactionType.WRITE);
            var committedProps = new Dictionary<string, object>
            {
                ["id"] = "p2",
                ["name"] = "Grace"
            };
            db.NodeTables["Person"].Upsert(committedTx, "p2", committedProps);
            db.GraphLog.AppendNode("Person", "p2", committedProps);
            db.TransactionManager.Commit(conn.ClientContext, committedTx);

            SimulateCrashClose(db);
            db = null;

            using var snapshotDb = BogDatabase.Open(dbPath, new BogDatabaseOptions().WithReadOnly());
            using var snapshotConn = new BogConnection(snapshotDb);
            Assert.Null(snapshotConn.ReadNode("Person", "p2"));

            using var committedDb = BogDatabase.Open(
                dbPath,
                new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
            using var committedConn = new BogConnection(committedDb);
            var recoveredNode = committedConn.ReadNode("Person", "p2");
            Assert.NotNull(recoveredNode);
            Assert.Equal("Grace", recoveredNode!["name"]);
        }
        finally
        {
            db?.Dispose();
            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task Open_ReadOnly_InSeparateProcess_CanQueryWhileWriterProcessHoldsDatabase()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"bogdb_db_process_readonly_{Guid.NewGuid()}");
        var signalDir = Path.Combine(Path.GetTempPath(), $"bogdb_db_process_signals_{Guid.NewGuid()}");
        Directory.CreateDirectory(signalDir);

        try
        {
            using (var db = BogDatabase.Open(dbPath))
            using (var conn = new BogConnection(db))
            {
                conn.BeginWriteTransaction();
                conn.EnsureNodeTable("Person", new Dictionary<string, LogicalTypeID>
                {
                    ["id"] = LogicalTypeID.STRING,
                    ["name"] = LogicalTypeID.STRING
                });
                conn.UpsertNodeById("Person", "p1", new Dictionary<string, object>
                {
                    ["id"] = "p1",
                    ["name"] = "Ada"
                });
                conn.Commit();
            }

            var writerReadyFile = Path.Combine(signalDir, "writer.ready");
            var writerReleaseFile = Path.Combine(signalDir, "writer.release");
            var readerResultFile = Path.Combine(signalDir, "reader-result.json");

            using var writer = StartProcessHost("writer-hold", dbPath, writerReadyFile, writerReleaseFile);
            await WaitForFileAsync(writerReadyFile);

            using var reader = StartProcessHost("readonly-query", dbPath, readerResultFile, bool.FalseString);
            await WaitForExitAsync(reader, 15000);
            Assert.Equal(0, reader.ExitCode);

            var payload = JsonSerializer.Deserialize<ProcessHostQueryResult>(
                await File.ReadAllTextAsync(readerResultFile));
            Assert.NotNull(payload);
            Assert.Equal(new[] { "id", "name" }, payload!.Columns);
            Assert.Single(payload.Rows);
            Assert.Equal("p1", payload.Rows[0]["id"]?.ToString());
            Assert.Equal("Ada", payload.Rows[0]["name"]?.ToString());

            await File.WriteAllTextAsync(writerReleaseFile, "release");
            await WaitForExitAsync(writer, 15000);
            Assert.Equal(0, writer.ExitCode);
        }
        finally
        {
            if (Directory.Exists(signalDir))
            {
                try { Directory.Delete(signalDir, recursive: true); } catch { }
            }

            if (Directory.Exists(dbPath))
            {
                try { Directory.Delete(dbPath, recursive: true); } catch { }
            }
        }
    }

    [Theory]
    [InlineData("nextval('issued')", 40)]
    [InlineData("setval('issued', 71)", 71)]
    public async Task AcknowledgedSequenceValueSurvivesProcessExitWithActiveWriter(string expression, long issued)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var connection = new BogConnection(db))
            {
                Assert.True(connection.Query("CREATE NODE TABLE Pending(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(connection.Query("CREATE SEQUENCE issued START 40").IsSuccess);
            }

            using var child = StartProcessHost("advance-sequence-and-exit", path, "RETURN " + expression);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Assert.Equal(issued.ToString(), (await child.StandardOutput.ReadToEndAsync()).Trim());

            using var reopened = BogDatabase.Open(path);
            using var reader = new BogConnection(reopened);
            Assert.Equal(0L, reader.Query("MATCH (p:Pending) RETURN count(*)").GetNext().GetValue(0));
            Assert.Equal(issued + 1, reader.Query("RETURN nextval('issued')").GetNext().GetValue(0));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequenceCheckpointStaysWithOpenedDirectoryAfterPathChangesAndCrash(bool retargetLink)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var first = Path.Combine(root, "first", "db");
        var second = Path.Combine(root, "second", "db");
        try
        {
            using (var db = BogDatabase.Open(first))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE Pending(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE SEQUENCE issued START 33").IsSuccess);
            }
            using (var db = BogDatabase.Open(second))
            using (var conn = new BogConnection(db))
                Assert.True(conn.Query("CREATE SEQUENCE elsewhere START 55").IsSuccess);

            var link = Path.Combine(root, "current");
            if (retargetLink)
                Directory.CreateSymbolicLink(link, Path.GetDirectoryName(first)!);
            using var child = retargetLink
                ? StartProcessHost("advance-sequence-and-exit", Path.Combine(link, "db"),
                    "RETURN nextval('issued')", link, Path.GetDirectoryName(second)!)
                : StartProcessHost("advance-sequence-and-exit", first,
                    "RETURN nextval('issued')", Path.GetDirectoryName(second)!);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Assert.Equal("33", (await child.StandardOutput.ReadToEndAsync()).Trim());

            using var firstDb = BogDatabase.Open(first);
            using var secondDb = BogDatabase.Open(second);
            using var issuer = new BogConnection(firstDb);
            using var other = new BogConnection(secondDb);
            Assert.Equal(34L, issuer.Query("RETURN nextval('issued')").GetNext().GetValue(0));
            Assert.Equal("elsewhere", Assert.Single(secondDb.Catalog.GetSequenceEntries()).Name);
            Assert.Equal(55L, other.Query("RETURN nextval('elsewhere')").GetNext().GetValue(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnixSequenceDirectoryResolvesSymlinksBeforeParentComponents()
    {
        if (OperatingSystem.IsWindows()) return; // Win32 normalizes ".." before traversing links.
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "sub", "deep"));
            Directory.CreateSymbolicLink(Path.Combine(root, "jump"), "sub/deep");
            Directory.CreateSymbolicLink(Path.Combine(root, "current"), "jump/../db");
            using (var wrong = BogDatabase.Open(Path.Combine(root, "db")))
            using (var writer = new BogConnection(wrong))
                Assert.True(writer.Query("CREATE SEQUENCE other START 70").IsSuccess);

            using (var right = BogDatabase.Open(Path.Combine(root, "current")))
            using (var writer = new BogConnection(right))
            {
                Assert.True(writer.Query("CREATE SEQUENCE ticket START 41").IsSuccess);
                Assert.Equal(41L, writer.Query("RETURN nextval('ticket')").GetNext().GetValue(0));
            }
            using var reopened = BogDatabase.Open(Path.Combine(root, "sub", "db"));
            using var reader = new BogConnection(reopened);
            Assert.Equal(42L, reader.Query("RETURN nextval('ticket')").GetNext().GetValue(0));
            using var other = BogDatabase.Open(Path.Combine(root, "db"));
            Assert.Equal("other", Assert.Single(other.Catalog.GetSequenceEntries()).Name);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ReplacingTheLockedDirectoryCannotPublishAnAdvanceInAnotherDatabase()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(root, "db");
        var archive = Path.Combine(root, "archive");
        var other = Path.Combine(root, "other");
        try
        {
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE Pending(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE SEQUENCE ticket START 41").IsSuccess);
            }
            using (var db = BogDatabase.Open(other))
            using (var conn = new BogConnection(db))
                Assert.True(conn.Query("CREATE SEQUENCE other START 70").IsSuccess);

            using var child = StartProcessHost("replace-sequence-directory-and-exit", path,
                "RETURN nextval('ticket')", archive, other);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            bool moved = Directory.Exists(archive);
            Assert.True(moved || OperatingSystem.IsWindows());
            Assert.Equal(moved ? "advance rejected" : "rename denied", (await child.StandardOutput.ReadToEndAsync()).Trim());

            using var original = BogDatabase.Open(moved ? archive : path);
            using var issuer = new BogConnection(original);
            Assert.Equal(41L, issuer.Query("RETURN nextval('ticket')").GetNext().GetValue(0));
            using var second = BogDatabase.Open(other);
            Assert.Equal("other", Assert.Single(second.Catalog.GetSequenceEntries()).Name);
            using var reader = new BogConnection(second);
            Assert.Equal(70L, reader.Query("RETURN nextval('other')").GetNext().GetValue(0));
        }
        finally { Directory.Delete(root, true); }
    }

    // Move the directory after the checkpoint has opened catalog.bin and before
    // it opens the graph and index files. No timing or background thread is needed.
    private sealed class MoveDuringSerialization(Action move)
        : TableCatalogEntry(CatalogEntryType.NODE_TABLE_ENTRY, "checkpoint_marker")
    {
        private bool _moved;
        public override TableType GetTableType() => TableType.NODE;
        public override TableCatalogEntry Copy() => new NodeTableCatalogEntry(Name, 0);

        public override void Serialize(BinaryWriter writer)
        {
            if (!_moved)
            {
                move();
                _moved = true;
            }
            base.Serialize(writer);
            writer.Write(0u); // NodeTableCatalogEntry.PrimaryKeyPropertyID
        }
    }

    [Fact]
    public void DirectoryReplacedDuringCheckpointKeepsItsOwnGraphAfterReopen()
    {
        if (OperatingSystem.IsWindows()) return; // An open writer denies directory moves.
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var backup = Path.Combine(root, "backup");
        var archive = Path.Combine(root, "archive");
        try
        {
            foreach (var (path, id) in new[] { (live, 11), (backup, 22) })
            {
                using var seed = BogDatabase.Open(path);
                using var conn = new BogConnection(seed);
                Assert.True(conn.Query("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query($"CREATE (:P {{id:{id}}})").IsSuccess);
            }

            using (var db = BogDatabase.Open(live))
            {
                db.Catalog.CreateTableEntry(Core.Transaction.Transaction.DUMMY_TRANSACTION, new MoveDuringSerialization(() =>
                {
                    Directory.Move(live, archive);
                    Directory.Move(backup, live);
                }));
                try
                {
                    db.Checkpoint();
                    Assert.True(Directory.Exists(archive));
                }
                finally
                {
                    if (Directory.Exists(archive))
                    {
                        Directory.Move(live, backup);
                        Directory.Move(archive, live);
                    }
                }
            }
            using var restored = BogDatabase.Open(backup);
            using var reader = new BogConnection(restored);
            Assert.Equal(22L, reader.Query("MATCH (p:P) RETURN p.id").GetNext().GetInt64(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void RestoredCopyWithTheSameLockTokenRejectsTheOldWriter()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var backup = Path.Combine(root, "backup");
        var archive = Path.Combine(root, "archive");
        try
        {
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE SEQUENCE original START 10").IsSuccess);
                using var copy = Process.Start(new ProcessStartInfo("cp") { ArgumentList = { "-R", live, backup } })!;
                copy.WaitForExit();
                Assert.Equal(0, copy.ExitCode);
                Assert.True(conn.Query("CREATE SEQUENCE later START 20").IsSuccess);
                Directory.Move(live, archive);
                Directory.Move(backup, live);
                try
                {
                    Assert.Throws<IOException>(db.Checkpoint);
                    Assert.False(conn.Query("RETURN nextval('original')").IsSuccess);
                }
                finally
                {
                    Directory.Move(live, backup);
                    Directory.Move(archive, live);
                }
            }
            using var restored = BogDatabase.Open(backup);
            using var reader = new BogConnection(restored);
            Assert.Equal("original", Assert.Single(restored.Catalog.GetSequenceEntries()).Name);
            Assert.Equal(10L, reader.Query("RETURN nextval('original')").GetNext().GetInt64(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void SymlinkTargetCannotTraverseARegularFileBeforeDotDot()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using (BogDatabase.Open(Path.Combine(root, "db"))) { }
            File.WriteAllText(Path.Combine(root, "file"), "");
            var link = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(link, "file/../db");
            Assert.Throws<DirectoryNotFoundException>(() => BogDatabase.Open(link));
        }
        finally { Directory.Delete(root, true); }
    }

    private static void SeedRecoveryDatabase(string path, int id)
    {
        using var db = BogDatabase.Open(path);
        using var conn = new BogConnection(db);
        Assert.True(conn.Query("CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))").IsSuccess);
        Assert.True(conn.Query($"CREATE (:P {{id:{id}}})").IsSuccess);
    }

    [Theory]
    [InlineData("exit-after-stale-write")]
    [InlineData("exit-after-stale-commit")]
    [InlineData("exit-during-catalog-checkpoint")]
    public async Task DirectoryReplacementAndProcessExitPreserveBothCommittedGraphs(string operation)
    {
        if (OperatingSystem.IsWindows()) return; // An open writer denies the rename.
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        var backup = Path.Combine(root, "backup");
        try
        {
            SeedRecoveryDatabase(live, 11);
            SeedRecoveryDatabase(backup, 22);
            using var child = StartProcessHost(operation, live, archive, backup);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            foreach (var (path, id) in new[] { (archive, 11L), (live, 22L) })
            {
                using var db = BogDatabase.Open(path);
                using var conn = new BogConnection(db);
                Assert.Equal(id, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadOnlyRecoveryUsesOneDirectoryAndCheckpointGeneration(bool concurrentRename)
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var backup = Path.Combine(root, "backup");
        try
        {
            SeedRecoveryDatabase(live, 11);
            SeedRecoveryDatabase(backup, 22);
            using var checkpointWriter = concurrentRename ? BogDatabase.Open(live) : null;
            // This historical format needs the separate catalog. The FIFO pauses
            // the reader between loading the graph and selecting its catalog.
            using (var seed = BogDatabase.Open(live, new BogDatabaseOptions().WithReadOnly()))
                ColumnarTableSerializer.WriteSnapshot(Path.Combine(live, "graph-data.bin"), seed.NodeTables, seed.RelTables);
            var catalog = Path.Combine(live, "catalog.bin");
            var bytes = File.ReadAllBytes(catalog);
            File.Delete(catalog);
            using var fifo = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { catalog } })!;
            await fifo.WaitForExitAsync();
            Assert.Equal(0, fifo.ExitCode);
            var openingReader = Task.Run(() => BogDatabase.Open(live,
                new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState()));
            // Opening the FIFO's writer establishes that the reader opened the original catalog.
            await Task.Run(() =>
            {
                using var writer = new FileStream(catalog, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                if (checkpointWriter != null)
                {
                    using var writerConnection = new BogConnection(checkpointWriter);
                    var rename = writerConnection.Query("ALTER TABLE P RENAME TO Human");
                    Assert.True(rename.IsSuccess, rename.ErrorMessage);
                }
                Directory.Move(live, Path.Combine(root, "archive"));
                Directory.Move(backup, live);
                writer.Write(bytes);
            }).WaitAsync(TimeSpan.FromSeconds(15));
            using var db = await openingReader.WaitAsync(TimeSpan.FromSeconds(15));
            using var conn = new BogConnection(db);
            var table = concurrentRename ? "Human" : "P";
            Assert.Equal(11L, Assert.Single(conn.Query($"MATCH (p:{table}) RETURN p.id")).GetInt64(0));
            // Restore the writer's public pathname before its final checkpoint.
            Directory.Move(live, backup);
            Directory.Move(Path.Combine(root, "archive"), live);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void AutomaticCheckpointFailurePreservesTheCommittedQueryOutcome()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            SeedRecoveryDatabase(path, 11);
            using var db = BogDatabase.Open(path);
            using var conn = new BogConnection(db);
            var staged = Path.Combine(path, "graph-data.bin.tmp");
            Directory.CreateDirectory(staged); // Prevent graph snapshot staging after WAL commit.
            try
            {
                var write = conn.Query("CREATE (:P {id:99})");
                Assert.True(write.IsSuccess, write.ErrorMessage);
                using var recovered = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
                using var reader = new BogConnection(recovered);
                Assert.Single(reader.Query("MATCH (p:P {id:99}) RETURN p.id"));
            }
            finally { Directory.Delete(staged); }
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData("graph-data.bin.tmp", "CREATE NODE TABLE Q(id INT64, PRIMARY KEY(id))", "MATCH (q:Q) RETURN count(*)", 0L)]
    [InlineData("graph-data.bin.tmp", "CREATE REL TABLE RR(FROM P TO P)", "MATCH ()-[r:RR]->() RETURN count(*)", 0L)]
    [InlineData("catalog.bin.tmp", "ALTER TABLE P ADD age INT64 DEFAULT 42", "MATCH (p:P) RETURN p.age", 42L)]
    [InlineData("graph-data.bin.tmp", "ALTER TABLE P RENAME TO Human", "MATCH (p:Human) RETURN p.id", 11L)]
    public async Task CommittedAlterSurvivesInterruptedCheckpoint(string blockedFile, string alter, string query, long expected)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            using var child = StartProcessHost("exit-after-alter", live, blockedFile, alter);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 22);
            Directory.Delete(Path.Combine(archive, blockedFile));
            foreach (var options in new[] { new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState(), new BogDatabaseOptions() })
            {
                using var db = BogDatabase.Open(archive, options);
                using var conn = new BogConnection(db);
                Assert.Equal(expected, Assert.Single(conn.Query(query)).GetInt64(0));
            }
            using var replacement = BogDatabase.Open(live);
            using var reader = new BogConnection(replacement);
            Assert.Equal(22L, Assert.Single(reader.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void UnreadableCheckpointCannotBeReopenedOrOverwritten()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            SeedRecoveryDatabase(path, 11);
            var graph = Path.Combine(path, "graph-data.bin");
            var damaged = File.ReadAllBytes(graph)[..^1];
            File.WriteAllBytes(graph, damaged);
            foreach (bool readOnly in new[] { true, false })
            {
                Assert.Throws<InvalidDataException>(() =>
                {
                    using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly(readOnly));
                });
                Assert.Equal(damaged, File.ReadAllBytes(graph));
            }
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CombinedCheckpointLoadsWithoutReadingDamagedStandaloneCatalog(bool readOnly)
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            SeedRecoveryDatabase(path, 11);
            File.WriteAllBytes(Path.Combine(path, "catalog.bin"), []);
            using var db = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly(readOnly));
            using var conn = new BogConnection(db);
            Assert.Equal(11L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
        }
        finally { Directory.Delete(path, true); }
    }

    [Fact]
    public async Task LegacyRelationshipValueEndingInFooterMagicOpensReadOnly()
    {
        var path = Directory.CreateTempSubdirectory().FullName;
        try
        {
            const string payload = "abcdefghijklmnopBGID";
            using (var db = BogDatabase.Open(path))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE Person(id INT64, name STRING, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE REL TABLE R(FROM Person TO Person, s STRING)").IsSuccess);
                Assert.True(conn.Query("CREATE (:Person {id:1, name:'one'})").IsSuccess);
                Assert.True(conn.Query($"MATCH (p:Person) CREATE (p)-[:R {{s:'{payload}'}}]->(p)").IsSuccess);
            }
            var graph = Path.Combine(path, "graph-data.bin");
            using (var db = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly()))
                ColumnarTableSerializer.WriteSnapshot(graph, db.NodeTables, db.RelTables);
            Assert.EndsWith(payload, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(graph)));
            var resultPath = Path.Combine(path, "result.json");
            using var reader = StartProcessHost("readonly-query", path, resultPath, "true");
            await WaitForExitAsync(reader, 10000);
            Assert.True(reader.ExitCode == 0, await reader.StandardError.ReadToEndAsync());
            Assert.Contains("one", File.ReadAllText(resultPath));
            using var reopened = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly());
            using var query = new BogConnection(reopened);
            Assert.Equal(payload, Assert.Single(query.Query("MATCH ()-[r:R]->() RETURN r.s")).GetString(0));
        }
        finally { Directory.Delete(path, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecreatingATableRecoversOnlyItsNewRows(bool explicitTransaction)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(root, "db");
        try
        {
            SeedRecoveryDatabase(path, 11);
            string[] changes = ["CREATE (:P {id:12})", "DROP TABLE P",
                "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))", "CREATE (:P {id:22})"];
            if (explicitTransaction) changes = ["BEGIN TRANSACTION", .. changes, "COMMIT"];
            using var child = StartProcessHost(["exit-after-alter", path, "graph-data.bin.tmp", .. changes]);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            var archive = Path.Combine(root, "archive");
            Directory.Move(path, archive);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(22L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RenameRecreateAndDropKeepsTheNewTableAcrossRecoveryCheckpoint()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var path = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(path, 11);
            using var child = StartProcessHost("exit-after-alter", path, "graph-data.bin.tmp", "BEGIN TRANSACTION",
                "ALTER TABLE P RENAME TO Old", "CREATE NODE TABLE P(id INT64, PRIMARY KEY(id))",
                "CREATE (:P {id:22})", "DROP TABLE Old", "COMMIT");
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(path, archive);
            SeedRecoveryDatabase(path, 33);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));

            // The final open reads the recovered writer's checkpoint.
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(22L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
            }
            using var replacement = BogDatabase.Open(path, new BogDatabaseOptions().WithReadOnly());
            using var reader = new BogConnection(replacement);
            Assert.Equal(33L, Assert.Single(reader.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RolledBackTableIdGapPreservesDropAndRecreateDuringRecovery()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            const string create = "CREATE NODE TABLE X(id INT64, PRIMARY KEY(id))";
            using var child = StartProcessHost("exit-after-alter", live, "graph-data.bin.tmp",
                "BEGIN TRANSACTION", "CREATE NODE TABLE Aborted(id INT64, PRIMARY KEY(id))", "ROLLBACK",
                "BEGIN TRANSACTION", create, "CREATE (:X {id:12})", "DROP TABLE X", create, "CREATE (:X {id:22})", "COMMIT");
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 33);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(22L, Assert.Single(conn.Query("MATCH (x:X) RETURN x.id")).GetInt64(0));
                Assert.Equal(11L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("DROP TABLE P", false)]
    [InlineData("ALTER TABLE P RENAME TO Old", false)]
    [InlineData("ALTER TABLE P RENAME TO Old", true)]
    public async Task RecoveryKeepsTableIdentityAcrossNonTransactionalDdl(string ddl, bool reuseName)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            bool renamed = ddl.StartsWith("ALTER", StringComparison.Ordinal);
            var created = !renamed || reuseName ? "P" : "Other";
            var changes = new List<string> { "BEGIN TRANSACTION", ddl, "ROLLBACK" };
            // A data-only commit may follow the unlogged rename before any further DDL.
            if (renamed && reuseName) changes.Add("CREATE (:Old {id:12})");
            changes.AddRange(["BEGIN TRANSACTION", $"CREATE NODE TABLE {created}(id INT64, PRIMARY KEY(id))",
                $"CREATE (:{created} {{id:22}})"]);
            if (renamed && !reuseName) changes.Add("CREATE (:Old {id:12})");
            changes.Add("COMMIT");
            using var child = StartProcessHost(["exit-after-alter", live, "graph-data.bin.tmp", .. changes]);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 77);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(22L, Assert.Single(conn.Query($"MATCH (p:{created}) RETURN p.id")).GetInt64(0));
                if (renamed)
                    Assert.Equal(new long[] { 11, 12 }, conn.Query("MATCH (p:Old) RETURN p.id ORDER BY p.id").Select(row => row.GetInt64(0)));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("rename", "tag", 42)]
    [InlineData("add", "tag", 87)]
    [InlineData("reuse", "val", 87)]
    public async Task RolledBackPropertyDdlRecoversRowValues(string operation, string field, long expected)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE P(id INT64, val INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE (:P {id:11,val:42})").IsSuccess);
            }
            string[] ddl = operation switch
            {
                "rename" => ["ALTER TABLE P RENAME val TO tag"],
                "add" => ["ALTER TABLE P ADD tag INT64 DEFAULT 87"],
                _ => ["ALTER TABLE P DROP val", "ALTER TABLE P ADD val INT64 DEFAULT 87"]
            };
            using var child = StartProcessHost(["exit-after-alter", live, "graph-data.bin.tmp", "BEGIN TRANSACTION",
                .. ddl, "CREATE (:P {id:99})", "ROLLBACK", "CREATE NODE TABLE Other(id INT64, PRIMARY KEY(id))"]);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 77);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(expected, Assert.Single(conn.Query($"MATCH (p:P) RETURN p.{field}")).GetInt64(0));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LegacyDataCommitsFollowTableIdsAcrossUnloggedRenames()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE Q(id INT64, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE (:Q {id:21})").IsSuccess);
            }

            // Emit the old writer's actual record sequence. It logged each insert's OID
            // and graph name, but only the final catalog after the three renames.
            using (var db = BogDatabase.Open(live, new BogDatabaseOptions().WithReadOnly()))
            using (var wal = new WAL(live, false, false))
            using (var graph = new GraphLogWriter(live, wal, false))
            {
                var tx = BogDb.Core.Transaction.Transaction.DUMMY_TRANSACTION;
                foreach (var (from, to, key) in new[] { ("P", "Mid", 12L), ("Q", "P", 22L), ("Mid", "Q", 13L) })
                {
                    db.Catalog.RenameTableEntry(tx, from, to);
                    uint id = (uint)db.Catalog.GetTableCatalogEntry(tx, to)!.TableID;
                    wal.LogBeginTransaction();
                    wal.LogTableInsertion(id, 0, ["id"], [[key]]);
                    graph.AppendNode(to, key, new() { ["id"] = key });
                    wal.LogAndFlushCommit(tx, (long)graph.GetFileSize());
                }
                // Both OIDs appear in one commit. A transaction-wide ID alone cannot
                // distinguish these writes to the two reused names.
                wal.LogBeginTransaction();
                foreach (var (name, key) in new[] { ("P", 23L), ("Q", 14L) })
                {
                    uint id = (uint)db.Catalog.GetTableCatalogEntry(tx, name)!.TableID;
                    wal.LogTableInsertion(id, 0, ["id"], [[key]]);
                    graph.AppendNode(name, key, new() { ["id"] = key });
                }
                wal.LogAndFlushCommit(tx, (long)graph.GetFileSize());
                wal.LogBeginTransaction();
                wal.LogCatalogSnapshot(db.Catalog.SerializeToBytes());
                wal.LogAndFlushCommit(tx, (long)graph.GetFileSize());
            }
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 77);
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal(new long[] { 21, 22, 23 }, conn.Query("MATCH (p:P) RETURN p.id ORDER BY p.id").Select(row => row.GetInt64(0)));
                Assert.Equal(new long[] { 11, 12, 13, 14 }, conn.Query("MATCH (p:Q) RETURN p.id ORDER BY p.id").Select(row => row.GetInt64(0)));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SchemalessWriteDoesNotFollowCatalogTableZero()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE P(id STRING, PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE (:P {id:'one'})").IsSuccess);
            }
            using var child = StartProcessHost("exit-after-schemaless-write", live, "graph-data.bin.tmp", "ALTER TABLE P RENAME TO Done");
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 77);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                Assert.Equal("one", Assert.Single(db.EnumerateNodeRows("Done")).Key);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("roundtrip")]
    [InlineData("swap")]
    [InlineData("recreate")]
    [InlineData("legacy-zero")]
    public void LegacyDataCommitsRecoverByTableIncarnation(string history)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
                foreach (var (name, key) in new[] { ("P", 11), ("Q", 21) })
                {
                    Assert.True(conn.Query($"CREATE NODE TABLE {name}(id INT64, v INT64, PRIMARY KEY(id))").IsSuccess);
                    Assert.True(conn.Query($"CREATE (:{name} {{id:{key},v:{key}}})").IsSuccess);
                }
            using (var db = BogDatabase.Open(live, new BogDatabaseOptions().WithReadOnly()))
            using (var wal = new WAL(live, false, false))
            using (var graph = new GraphLogWriter(live, wal, false))
            {
                var tx = BogDb.Core.Transaction.Transaction.DUMMY_TRANSACTION;
                uint Id(string name) => (uint)db.Catalog.GetTableCatalogEntry(tx, name)!.TableID;
                void Insert(string name, long key)
                {
                    wal.LogTableInsertion(Id(name), 0, ["id", "v"], [[key, key]]);
                    graph.AppendNode(name, key, new() { ["id"] = key, ["v"] = key });
                }
                void Commit() => wal.LogAndFlushCommit(tx, (long)graph.GetFileSize());
                wal.LogBeginTransaction();
                if (history == "legacy-zero")
                {
                    // Pre-fix direct API writers recorded a schemaless table as OID zero.
                    wal.LogTableInsertion(0, 0, ["id", "v"], [[33L, 33L]]);
                    graph.AppendNode("Loose", 33L, new() { ["id"] = 33L, ["v"] = 33L });
                    Commit();
                    db.Catalog.IncrementVersion();
                }
                else if (history == "recreate")
                {
                    var replacement = db.Catalog.GetTableCatalogEntry(tx, "P")!.Copy();
                    db.Catalog.DropTableEntry(tx, "P");
                    db.Catalog.CreateTableEntry(tx, replacement);
                    Insert("P", 22);
                    Commit();
                }
                else
                {
                    db.Catalog.RenameTableEntry(tx, "P", "Mid");
                    if (history == "roundtrip")
                    {
                        Insert("Mid", 12);
                        Commit();
                        db.Catalog.RenameTableEntry(tx, "Mid", "P");
                    }
                    else
                    {
                        db.Catalog.RenameTableEntry(tx, "Q", "P");
                        db.Catalog.RenameTableEntry(tx, "Mid", "Q");
                        wal.LogNodeUpdate(Id("P"), 1, 0, 77L);
                        wal.LogNodeUpdate(Id("Q"), 1, 0, 88L);
                        graph.AppendNode("P", 21L, new() { ["id"] = 21L, ["v"] = 77L });
                        graph.AppendNode("Q", 11L, new() { ["id"] = 11L, ["v"] = 88L });
                        Commit();
                    }
                }
                wal.LogBeginTransaction();
                if (history == "legacy-zero")
                {
                    db.Catalog.RenameTableEntry(tx, "P", "Done");
                    graph.AppendSchemaChange(GraphLogRecordType.RenameTable, "P", "Done");
                }
                else
                {
                    var other = new NodeTableCatalogEntry("Other", 0);
                    var oid = db.Catalog.CreateTableEntry(tx, other);
                    wal.LogCreateTableRecord((uint)oid, other);
                }
                wal.LogCatalogSnapshot(db.Catalog.SerializeToBytes());
                Commit();
            }
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 99);
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                (long, long)[] Rows(string name) => conn.Query($"MATCH (p:{name}) RETURN p.id,p.v ORDER BY p.id")
                    .Select(r => (r.GetInt64(0), r.GetInt64(1))).ToArray();
                (long, long)[] expected = history switch
                {
                    "roundtrip" => [(11, 11), (12, 12)],
                    "swap" => [(21, 77)],
                    "legacy-zero" => [(11, 11)],
                    _ => [(22, 22)]
                };
                Assert.Equal(expected, Rows(history == "legacy-zero" ? "Done" : "P"));
                Assert.Equal(history == "swap" ? (11L, 88L) : (21L, 21L), Assert.Single(Rows("Q")));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RecoveredTableLookupsUseCatalogCasingRules()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            using var child = StartProcessHost("exit-after-alter", live, "graph-data.bin.tmp", "CREATE (:P {id:22})");
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 33);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                foreach (string table in new[] { "P", "p" })
                {
                    Assert.Equal(new long[] { 11, 22 }, db.EnumerateNodeRows(table).Select(row => (long)row.Key).Order());
                    var rows = db.EnumerateNodeRowsWithOffsets(table).ToArray();
                    Assert.Equal(new long[] { 11, 22 }, rows.Select(row => (long)row.Id).Order());
                    foreach (var row in rows)
                    {
                        Assert.True(db.TryGetNodeOffset(table, row.Id, out var offset));
                        Assert.Equal(row.Offset, offset);
                        Assert.True(db.TryGetNodeRowByOffset(table, offset, null, out var found));
                        Assert.Equal(row.Id, found!.Id);
                    }
                }
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task SwappedTableNamesRecoverWithTheirCommittedSchemas()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var moved = Path.Combine(root, "archive");
        try
        {
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE NODE TABLE A(id INT64,aa STRING,PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE NODE TABLE B(id INT64,bb STRING,PRIMARY KEY(id))").IsSuccess);
                Assert.True(conn.Query("CREATE (:A {id:1,aa:'apple'})").IsSuccess);
                Assert.True(conn.Query("CREATE (:B {id:2,bb:'banana'})").IsSuccess);
            }
            using var child = StartProcessHost("exit-after-alter", live, "graph-data.bin.tmp", "BEGIN TRANSACTION",
                "ALTER TABLE A RENAME TO Temp", "ALTER TABLE B RENAME TO A", "ALTER TABLE Temp RENAME TO B", "COMMIT");
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, moved);
            SeedRecoveryDatabase(live, 33);
            Directory.Delete(Path.Combine(moved, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false, true })
            {
                using var db = BogDatabase.Open(moved, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                using var conn = new BogConnection(db);
                Assert.Equal("banana", Assert.Single(conn.Query("MATCH (a:A {id:2}) RETURN a.bb")).GetString(0));
                Assert.Equal("apple", Assert.Single(conn.Query("MATCH (b:B {id:1}) RETURN b.aa")).GetString(0));
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false, 11)]
    [InlineData(true, 22)]
    public async Task PublicNodeEnumerationMatchesCommittedRecovery(bool recreate, int expected)
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "live");
        var moved = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            string[] changes = recreate
                ? ["CREATE (:P {id:12})", "DROP TABLE P", "CREATE NODE TABLE P(id INT64,PRIMARY KEY(id))",
                    "CREATE (:P {id:22})", "COMMIT"]
                : ["CREATE (:P {id:77})", "CREATE NODE TABLE Ghost(id INT64, PRIMARY KEY(id))", "CREATE (:Ghost {id:77})"];
            using var child = StartProcessHost(["exit-after-alter", live, "graph-data.bin.tmp", "BEGIN TRANSACTION", .. changes]);
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, moved);
            SeedRecoveryDatabase(live, 33);
            using var db = BogDatabase.Open(moved, new BogDatabaseOptions().WithReadOnly().WithReadCommittedRecoveryState());
            using var conn = new BogConnection(db);
            Assert.Equal((long)expected, Assert.Single(conn.Query("MATCH (n:P) RETURN n.id")).GetInt64(0));
            Assert.Equal((long)expected, Assert.Single(db.EnumerateNodeRows("P")).Key);
            Assert.Empty(db.EnumerateNodeRowsWithOffsets("Ghost"));
            Assert.False(db.TryGetNodeOffset("Ghost", 77L, out _));
            Assert.False(db.TryGetNodeRowByOffset("Ghost", 0, null, out _));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task RenamedTableRecoveryUpdatesRelationshipEndpoints()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var live = Path.Combine(root, "db");
        var archive = Path.Combine(root, "archive");
        try
        {
            SeedRecoveryDatabase(live, 11);
            using (var db = BogDatabase.Open(live))
            using (var conn = new BogConnection(db))
            {
                Assert.True(conn.Query("CREATE REL TABLE R(FROM P TO P)").IsSuccess);
                Assert.True(conn.Query("CREATE (:P {id:22})").IsSuccess);
                Assert.True(conn.Query("MATCH (p:P {id:11}), (q:P {id:22}) CREATE (p)-[:R]->(q)").IsSuccess);
            }
            using var child = StartProcessHost("exit-after-alter", live, "graph-data.bin.tmp", "ALTER TABLE P RENAME TO Human");
            await WaitForExitAsync(child, 15000);
            Assert.True(child.ExitCode == 0, await child.StandardError.ReadToEndAsync());
            Directory.Move(live, archive);
            SeedRecoveryDatabase(live, 99);
            Directory.Delete(Path.Combine(archive, "graph-data.bin.tmp"));
            foreach (bool readOnly in new[] { true, false })
            {
                using var db = BogDatabase.Open(archive, new BogDatabaseOptions().WithReadOnly(readOnly).WithReadCommittedRecoveryState());
                var shard = db.ExtractGraphNeighborhood("Human", 11L);
                Assert.Equal(2, shard.Stats.NodeCount);
                Assert.Equal(1, shard.Stats.EdgeCount);
            }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WritableOpenCanTraverseMissingParentOnCreate()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var parent = Directory.CreateDirectory(Path.Combine(root, "parent")).FullName;
            var through = OperatingSystem.IsWindows() ? parent :
                Directory.CreateSymbolicLink(Path.Combine(root, "alias"), parent).FullName;
            SeedRecoveryDatabase(Path.Combine(through, "missing", "sub", "..", "db"), 11);
            using var db = BogDatabase.Open(Path.Combine(parent, "missing", "db"));
            using var conn = new BogConnection(db);
            Assert.Equal(11L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public async Task MacRemovableVolumeSupportsWritersReadersAndDirectoryReplacement(string fileSystem)
    {
        await WithMountedVolume(fileSystem, async mount =>
        {
            var live = Path.Combine(mount, "live");
            var archive = Path.Combine(mount, "archive");
            var backup = Path.Combine(mount, "backup");
            SeedRecoveryDatabase(live, 11);
            SeedRecoveryDatabase(backup, 22);
            using (var db = BogDatabase.Open(live))
            {
                var temporary = Path.Combine(db.StoragePath, "extension.tmp");
                await using (var file = DatabaseFiles.Open(temporary, FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.DeleteOnClose))
                {
                    Assert.True(file.IsAsync);
                    await file.WriteAsync(new byte[] { 42 });
                    file.Position = 0;
                    var value = new byte[1];
                    Assert.Equal(1, await file.ReadAsync(value));
                    Assert.Equal(42, value[0]);
                    Assert.True(File.Exists(Path.Combine(live, "extension.tmp")));
                }
                Assert.False(File.Exists(Path.Combine(live, "extension.tmp")));
                using (DatabaseFiles.Open(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.Read, 4096, FileOptions.WriteThrough | FileOptions.DeleteOnClose)) { }
                Assert.False(DatabaseFiles.Exists(temporary));
                var options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.WriteThrough;
                await using (var file = DatabaseFiles.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, options))
                    await file.WriteAsync(new byte[] { 17 });
                using (var file = DatabaseFiles.Open(temporary, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess))
                    Assert.Equal(17, file.ReadByte());
                DatabaseFiles.Delete(temporary);
                Assert.Throws<PlatformNotSupportedException>(() =>
                    DatabaseFiles.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.Encrypted));
                Assert.False(DatabaseFiles.Exists(temporary));
                using var writer = new BogConnection(db);
                Assert.True(writer.Query("CREATE (:P {id:12})").IsSuccess);
                db.Checkpoint();
                using var ro = BogDatabase.Open(live, new BogDatabaseOptions().WithReadOnly());
                using var reader = new BogConnection(ro);
                Assert.Equal(new long[] { 11, 12 }, reader.Query("MATCH (p:P) RETURN p.id ORDER BY p.id").Select(r => r.GetInt64(0)));
                db.Catalog.CreateTableEntry(Core.Transaction.Transaction.DUMMY_TRANSACTION, new MoveDuringSerialization(() =>
                {
                    Directory.Move(live, archive);
                    Directory.Move(backup, live);
                }));
                try
                {
                    db.Checkpoint();
                    Assert.Contains("moved or replaced", writer.Query("CREATE (:P {id:99})").ErrorMessage);
                }
                finally
                {
                    if (Directory.Exists(archive))
                    {
                        Directory.Move(live, backup);
                        Directory.Move(archive, live);
                    }
                }
            }
            using var replacement = BogDatabase.Open(backup, new BogDatabaseOptions().WithReadOnly());
            using var conn = new BogConnection(replacement);
            Assert.Equal(22L, Assert.Single(conn.Query("MATCH (p:P) RETURN p.id")).GetInt64(0));
        });
    }

    private static async Task WithMountedVolume(string fileSystem, Func<string, Task> verify)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var root = Directory.CreateTempSubdirectory().FullName;
        var image = Path.Combine(root, "volume.dmg");
        var mount = Directory.CreateDirectory(Path.Combine(root, "volume")).FullName;
        async Task RunDiskTool(params string[] args)
        {
            var start = new ProcessStartInfo("/usr/bin/hdiutil") { RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            await WaitForExitAsync(process, 60000);
            Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync());
        }

        try
        {
            await RunDiskTool("create", "-size", "96m", "-fs", fileSystem, "-volname", "BOGDBTEST", image);
            await RunDiskTool("attach", "-nobrowse", "-mountpoint", mount, image);
            try
            {
                await verify(mount);
            }
            finally { await RunDiskTool("detach", mount); }
        }
        finally
        {
            // A failed detach must never recursively delete a mounted volume.
            if (!Directory.EnumerateFileSystemEntries(mount).Any()) Directory.Delete(root, true);
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
    private static extern int GetDescriptorFlags(Microsoft.Win32.SafeHandles.SafeFileHandle fd, int command);

    private static Task CheckFileOnMountedVolume(string fileSystem, Action<string, FileOptions> verify) =>
        WithMountedVolume(fileSystem, mount =>
        {
            var live = Path.Combine(mount, "live");
            using var db = BogDatabase.Open(live);
            var path = Path.Combine(db.StoragePath, "mode-test");
            foreach (var options in new[] { FileOptions.None, FileOptions.Asynchronous | FileOptions.WriteThrough })
            {
                File.WriteAllText(Path.Combine(live, "mode-test"), "abcdef");
                verify(path, options);
            }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task MacRemovableVolumeRejectsInvalidSharingBeforeTruncation(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                DatabaseFiles.Open(path, FileMode.Create, FileAccess.Write, (FileShare)1024, 4096, options));
            using var reader = new StreamReader(DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            Assert.Equal("abcdef", reader.ReadToEnd());
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task MacRemovableVolumeEnforcesOriginalAppendBoundary(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            using (var file = DatabaseFiles.Open(path, FileMode.Append, FileAccess.Write, FileShare.None, 4096, options))
            {
                Assert.Equal(6, file.Position);
                Assert.Throws<IOException>(() => file.Position = 0);
                Assert.Throws<IOException>(() => file.Seek(-1, SeekOrigin.Current));
                Assert.Throws<IOException>(() => file.SetLength(1));
                Assert.Equal(6, file.Position);
                file.WriteByte((byte)'g');
            }
            using var reader = new StreamReader(DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            Assert.Equal("abcdefg", reader.ReadToEnd());
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task MacRemovableVolumeHonorsHandleInheritance(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            foreach (var share in new[] { FileShare.Read, FileShare.Read | FileShare.Inheritable })
            {
                using var file = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, share, 4096, options);
                Assert.Equal(share.HasFlag(FileShare.Inheritable) ? 0 : 1, GetDescriptorFlags(file.SafeFileHandle, 1)); // F_GETFD
            }
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task MacRemovableVolumeStreamNameIdentifiesTheOpenFile(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            using var stream = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, options);
            var otherPath = Path.Combine(Path.GetDirectoryName(path)!, "other");
            using var other = DatabaseFiles.Open(otherPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
            other.Write("other file"u8);
            other.Flush();
            Assert.Equal("abcdef", File.ReadAllText(stream.Name));
            using var reader = new StreamReader(DatabaseFiles.Open(stream.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
            Assert.Equal("abcdef", reader.ReadToEnd());
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task PublishedFileNameRespectsExclusiveSharing(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            using var stream = DatabaseFiles.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 4096, options);
            foreach (var name in new[] { path, stream.Name, path })
                Assert.Throws<IOException>(() => DatabaseFiles.Open(name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task PublishedFileNameSupportsDeleteOnClose(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            using var stream = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, options);
            using (DatabaseFiles.Open(stream.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096,
                       options | FileOptions.DeleteOnClose)) { }
            Assert.False(DatabaseFiles.Exists(path));
            Assert.Equal((int)'a', stream.ReadByte());
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task PublishedFileNameSupportsExistenceAndIndependentOpens(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            using var stream = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, options);
            Assert.True(DatabaseFiles.Exists(stream.Name));
            var moved = path + ".moved";
            DatabaseFiles.Replace(path, moved);
            DatabaseFiles.WriteAllText(path, "replacement");
            try
            {
                using var writer = DatabaseFiles.Open(stream.Name, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                writer.WriteByte((byte)'X');
                writer.Flush();
                Assert.Equal(0, stream.Position);
                Assert.Equal((int)'X', stream.ReadByte());
                Assert.Equal("replacement", DatabaseFiles.ReadAllText(path));
            }
            finally { DatabaseFiles.Delete(moved); }
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task MacRemovableVolumeDistinguishesMissingFilesAndDirectories(string fileSystem) =>
        CheckFileOnMountedVolume(fileSystem, (path, options) =>
        {
            foreach (var mode in new[] { FileMode.Open, FileMode.Truncate })
            {
                var missing = path + ".missing";
                var error = Assert.Throws<FileNotFoundException>(() =>
                    DatabaseFiles.Open(missing, mode, FileAccess.Write, FileShare.None, 4096, options));
                Assert.Equal(missing, error.FileName);
                Assert.Throws<DirectoryNotFoundException>(() =>
                    DatabaseFiles.Open(Path.Combine(missing, "child"), mode, FileAccess.Write, FileShare.None, 4096, options));
            }
        });

    [Theory]
    [InlineData("ExFAT")]
    [InlineData("MS-DOS FAT32")]
    public Task LongRemovableVolumePathsSupportCreateAndTruncate(string fileSystem) =>
        WithMountedVolume(fileSystem, mount =>
        {
            using var db = BogDatabase.Open(Path.Combine(mount, "data"));
            var subdir = Path.Combine(Enumerable.Repeat(new string('d', 190), 5).ToArray());
            var folder = Path.Combine(db.StoragePath, subdir);
            DatabaseFiles.CreateDirectory(folder);
            var file = Path.Combine(folder, new string('f', 46));
            try
            {
                using (var stream = DatabaseFiles.Open(file, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                    stream.Write("original data"u8);
                Assert.Equal("original data", DatabaseFiles.ReadAllText(file));
                using (var stream = DatabaseFiles.Open(file, FileMode.Truncate, FileAccess.ReadWrite, FileShare.None))
                {
                    Assert.Equal(0, stream.Length);
                    stream.WriteByte(42);
                }
                using var reader = DatabaseFiles.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                Assert.Equal(42, reader.ReadByte());
                Assert.True(DatabaseFiles.Exists(reader.Name));
            }
            finally { DatabaseFiles.Delete(file); }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("ExFAT", false)]
    [InlineData("ExFAT", true)]
    [InlineData("MS-DOS FAT32", false)]
    [InlineData("MS-DOS FAT32", true)]
    public Task LongStreamNamesReopenThePinnedFile(string fileSystem, bool rename) =>
        WithMountedVolume(fileSystem, mount =>
        {
            using var db = BogDatabase.Open(Path.Combine(mount, "data"));
            string folder = Path.Combine(db.StoragePath, Path.Combine(Enumerable.Repeat(new string('d', 190), 5).ToArray()));
            DatabaseFiles.CreateDirectory(folder);
            var path = Path.Combine(folder, new string('f', 53));
            DatabaseFiles.WriteAllText(path, "original");
            using var stream = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(Path.Combine(mount, "data", path[(db.StoragePath.Length + 1)..])) > 1024);
            using (var writer = DatabaseFiles.Open(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                Assert.Equal("original", File.ReadAllText(writer.Name));
            string published = stream.Name;
            if (rename)
            {
                DatabaseFiles.Replace(path, path + "2");
                DatabaseFiles.WriteAllText(path, "replacement");
            }
            Assert.Equal("original", File.ReadAllText(published));
            using (var reader = DatabaseFiles.Open(stream.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                Assert.Equal((int)'o', reader.ReadByte());
                Assert.Equal(0, stream.Position);
            }
            if (rename)
            {
                using (DatabaseFiles.Open(published, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite)) { }
                Assert.Equal("replacement", DatabaseFiles.ReadAllText(path));
                Assert.Equal("", DatabaseFiles.ReadAllText(path + "2"));
            }
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("ExFAT", "expire")]
    [InlineData("ExFAT", "move")]
    [InlineData("ExFAT", "mutate")]
    [InlineData("MS-DOS FAT32", "expire")]
    [InlineData("MS-DOS FAT32", "move")]
    [InlineData("MS-DOS FAT32", "mutate")]
    public Task PublishedStreamNamesIdentifyLongFiles(string fileSystem, string operation) =>
        WithMountedVolume(fileSystem, mount =>
        {
            using var db = BogDatabase.Open(Path.Combine(mount, "data"));
            var folder = Path.Combine(db.StoragePath, Path.Combine(Enumerable.Repeat(new string('d', 190), 5).ToArray()));
            string path = Path.Combine(folder, "one", new string('a', 53));
            string other = Path.Combine(folder, "two", new string('b', 53));
            DatabaseFiles.CreateDirectory(Path.GetDirectoryName(path)!);
            DatabaseFiles.CreateDirectory(Path.GetDirectoryName(other)!);
            DatabaseFiles.WriteAllText(path, "original");
            DatabaseFiles.WriteAllText(other, "unrelated");
            FileStream Open(string name) => DatabaseFiles.Open(name, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            if (operation == "expire")
            {
                string saved;
                using (var first = Open(path)) saved = first.Name;
                using var next = Open(other);
                Assert.NotEqual(saved, next.Name);
                Assert.ThrowsAny<IOException>(() => File.ReadAllText(saved));
                Assert.ThrowsAny<IOException>(() => DatabaseFiles.WriteAllText(saved, "overwritten"));
                Assert.Equal("unrelated", DatabaseFiles.ReadAllText(other));
                Assert.Equal("original", DatabaseFiles.ReadAllText(path));
            }
            else if (operation == "move")
            {
                using var stream = Open(path);
                string saved = stream.Name;
                DatabaseFiles.Replace(path, other);
                DatabaseFiles.WriteAllText(path, "replacement");
                Assert.Equal("original", File.ReadAllText(saved));
                Assert.Equal("original", DatabaseFiles.ReadAllText(stream.Name));
                Assert.Equal(8, DatabaseFiles.Length(saved));
                using (DatabaseFiles.Open(saved, FileMode.Truncate, FileAccess.Write, FileShare.ReadWrite)) { }
                Assert.Equal("", DatabaseFiles.ReadAllText(other));
                Assert.Equal("replacement", DatabaseFiles.ReadAllText(path));
            }
            else
            {
                using var stream = Open(path);
                using var destination = Open(other);
                string saved = stream.Name;
                DatabaseFiles.Replace(saved, destination.Name);
                Assert.False(DatabaseFiles.Exists(path));
                Assert.Equal("original", DatabaseFiles.ReadAllText(other));
                DatabaseFiles.Delete(saved);
                Assert.False(DatabaseFiles.Exists(other));
            }
            return Task.CompletedTask;
        });

    private static Process StartProcessHost(params string[] args)
    {
        var helperDllPath = GetProcessHostDllPath();
        var psi = new ProcessStartInfo("dotnet")
        {
            ArgumentList = { "exec", helperDllPath },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        var process = Process.Start(psi);
        Assert.NotNull(process);
        return process!;
    }

    private static string GetProcessHostDllPath()
    {
        var repoRoot = FindRepoRoot();
        var targetDirectory = new DirectoryInfo(AppContext.BaseDirectory);
        var targetFramework = targetDirectory.Name;
        var configuration = targetDirectory.Parent?.Name ?? "Debug";
        var helperDllPath = Path.Combine(
            repoRoot,
            "BogDb.Tests.ProcessHost",
            "bin",
            configuration,
            targetFramework,
            "BogDb.Tests.ProcessHost.dll");

        Assert.True(File.Exists(helperDllPath), $"Process host not found at {helperDllPath}");
        return helperDllPath;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BogDb.slnx")))
                return dir.FullName;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find repo root (BogDb.slnx not found).");
    }

    private static async Task WaitForFileAsync(string path, int timeoutMs = 15000)
    {
        var sw = Stopwatch.StartNew();
        while (!File.Exists(path))
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException($"Timed out waiting for file '{path}'.");

            await Task.Delay(100);
        }
    }

    private static async Task WaitForExitAsync(Process process, int timeoutMs)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return;
        }
        catch (OperationCanceledException)
        {
        }

        try { process.Kill(entireProcessTree: true); } catch { }
        throw new TimeoutException($"Process '{process.ProcessName}' did not exit within {timeoutMs} ms.\nSTDOUT:\n{await process.StandardOutput.ReadToEndAsync()}\nSTDERR:\n{await process.StandardError.ReadToEndAsync()}");
    }

    private static void SimulateCrashClose(BogDatabase db)
    {
        var databaseType = typeof(BogDatabase);

        var graphLogProp = databaseType.GetProperty("GraphLog", BindingFlags.Instance | BindingFlags.NonPublic);
        (graphLogProp?.GetValue(db) as IDisposable)?.Dispose();

        var storageManagerProp = databaseType.GetProperty("StorageManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        (storageManagerProp?.GetValue(db) as IDisposable)?.Dispose();

        db.BufferManager.Dispose();
    }

    private sealed class ProcessHostQueryResult
    {
        public string[] Columns { get; set; } = Array.Empty<string>();
        public Dictionary<string, object?>[] Rows { get; set; } = Array.Empty<Dictionary<string, object?>>();
    }
}
