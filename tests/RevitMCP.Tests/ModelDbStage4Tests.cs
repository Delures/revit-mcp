using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RevitMCP.Cli.Database;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    public class ModelDbStage4Tests : IDisposable
    {
        private readonly string _tempRoot;

        public ModelDbStage4Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_Stage4Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }

        private string WriteDumpFile(IEnumerable<ModelDbDumpRecord> records)
        {
            string path = Path.Combine(_tempRoot, $"dump_{Guid.NewGuid():N}.ndjson");
            var opts = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            foreach (var rec in records)
            {
                writer.WriteLine(JsonSerializer.Serialize(rec, opts));
            }
            return path;
        }

        [Fact]
        public void Stage4_FreshnessMeta_PersistsAcrossStoreRestart_AndSupportsUpToDate()
        {
            string dbRoot = Path.Combine(_tempRoot, "db");
            var store1 = new ModelDbStore(dbRoot);

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 10, Name = "Level 1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-w1", ElementId = 100, IsType = true, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "W200" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "el-w1", ElementId = 1001, IsType = false, Category = "Walls", CategoryId = -2000011, TypeUniqueId = "type-w1", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = -1001, Name = "Mark", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001, ValueText = "W-01" }
            });

            var fullRes = store1.ImportDump(new SyncDbPluginResult
            {
                Success = true,
                SyncMode = "full",
                DocKey = "doc-stage4-a",
                DocTitle = "ModelA",
                RevitVersion = "2025",
                DumpFilePath = dump,
                IncludeParams = true,
                DocVersionGuid = "11111111-2222-3333-4444-555555555555",
                DocNumberOfSaves = 7,
                DocIsModified = false,
                PluginSessionId = "sess-abc",
                PluginChangeSeq = 12,
                ScopeHash = "scope-hash-1",
                UnitsHash = "units-hash-1"
            });

            Assert.True(fullRes.Success);
            Assert.Equal("full", fullRes.SyncMode);
            Assert.Equal(1, fullRes.DbRevision);

            // New ModelDbStore instance simulates CLI restart (LastSyncedDocKey is null)
            var store2 = new ModelDbStore(dbRoot);
            SyncDbKnownState? known = store2.TryReadKnownState();
            Assert.NotNull(known);
            Assert.Equal("doc-stage4-a", known!.DocKey);
            Assert.Equal("11111111-2222-3333-4444-555555555555", known.DocVersionGuid);
            Assert.Equal(7, known.DocNumberOfSaves);
            Assert.False(known.DocIsModified);
            Assert.Equal("sess-abc", known.PluginSessionId);
            Assert.Equal(12, known.PluginChangeSeq);
            Assert.Equal("scope-hash-1", known.ScopeHash);
            Assert.Equal("units-hash-1", known.UnitsHash);

            // Simulate plugin returning up_to_date with no dump file
            var upToDateRes = store2.ImportDump(new SyncDbPluginResult
            {
                Success = true,
                SyncMode = "up_to_date",
                DocKey = "doc-stage4-a",
                DocTitle = "ModelA",
                RevitVersion = "2025",
                IncludeParams = true,
                ExportDurationMs = 3
            });

            Assert.True(upToDateRes.Success);
            Assert.Equal("up_to_date", upToDateRes.SyncMode);
            Assert.Equal(1, upToDateRes.DbRevision);
            Assert.Equal(1, upToDateRes.ElementCount);
            Assert.Equal(1, upToDateRes.TypeCount);
            Assert.Equal(1, upToDateRes.ParameterCount);
        }

        [Fact]
        public void Stage4_DeltaImport_UpdatesDeletesAndPreservesRowIdAndExistingFKs()
        {
            string dbRoot = Path.Combine(_tempRoot, "db");
            var store = new ModelDbStore(dbRoot);

            // 1. Initial full snapshot: 1 type, 2 walls (w1, w2), 1 door (d1 hosted on w1)
            string fullDump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 10, Name = "Level 1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-w1", ElementId = 100, IsType = true, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "W200" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "el-w1", ElementId = 1001, IsType = false, Category = "Walls", CategoryId = -2000011, TypeUniqueId = "type-w1", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = -1001, Name = "Mark", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001, ValueText = "W-OLD" },
                new ModelDbDumpRecord { Kind = "geo", LocKind = "line", LocX = 0, LocY = 0, LocZ = 0, EndX = 3000, EndY = 0, EndZ = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "el-w2", ElementId = 1002, IsType = false, Category = "Walls", CategoryId = -2000011, TypeUniqueId = "type-w1", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001, ValueText = "W-DEL" }
            });

            var fullRes = store.ImportDump(new SyncDbPluginResult
            {
                Success = true,
                SyncMode = "full",
                DocKey = "doc-stage4-delta",
                DocTitle = "DeltaModel",
                RevitVersion = "2025",
                DumpFilePath = fullDump,
                IncludeParams = true,
                IncludeGeometry = true,
                IncludeRelations = true,
                DocVersionGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                DocNumberOfSaves = 2,
                PluginSessionId = "sess-1",
                PluginChangeSeq = 5,
                ScopeHash = "sc-1",
                UnitsHash = "un-1"
            });
            Assert.True(fullRes.Success);

            // Capture original row_id of el-w1 before delta
            var rowBefore = store.QuerySql(new QuerySqlRequest { Sql = "SELECT row_id FROM elements WHERE unique_id = 'el-w1'" });
            long w1RowIdBefore = Convert.ToInt64(rowBefore.Rows[0][0]);

            // 2. Delta snapshot:
            //    - Delete el-w2 (ElementId 1002)
            //    - Update el-w1 Mark -> "W-NEW"
            //    - Add new door el-d1 hosted on el-w1 (referencing existing type-w1 not re-emitted, and host el-w1)
            string deltaDump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 10, Name = "Level 1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "el-w1", ElementId = 1001, IsType = false, Category = "Walls", CategoryId = -2000011, TypeUniqueId = "type-w1", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = -1001, Name = "Mark", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001, ValueText = "W-NEW" },
                new ModelDbDumpRecord { Kind = "geo", LocKind = "line", LocX = 0, LocY = 0, LocZ = 0, EndX = 4500, EndY = 0, EndZ = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "el-d1", ElementId = 2001, IsType = false, Category = "Doors", CategoryId = -2000023, LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001, ValueText = "D-01" },
                new ModelDbDumpRecord { Kind = "rel", HostUniqueId = "el-w1" }
            });

            var deltaRes = store.ImportDump(new SyncDbPluginResult
            {
                Success = true,
                SyncMode = "delta",
                DocKey = "doc-stage4-delta",
                DocTitle = "DeltaModel",
                RevitVersion = "2025",
                DumpFilePath = deltaDump,
                IncludeParams = true,
                IncludeGeometry = true,
                IncludeRelations = true,
                DocVersionGuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                DocNumberOfSaves = 2,
                DocIsModified = true,
                PluginSessionId = "sess-1",
                PluginChangeSeq = 9,
                ScopeHash = "sc-1",
                UnitsHash = "un-1",
                DeletedElementIds = new List<long> { 1002 }
            });

            Assert.True(deltaRes.Success, deltaRes.ErrorMessage);
            Assert.Equal("delta", deltaRes.SyncMode);
            Assert.Equal(2, deltaRes.DbRevision);
            Assert.Equal(2, deltaRes.DeltaUpdatedElements);
            Assert.Equal(1, deltaRes.DeltaDeletedElements);
            Assert.Equal(2, deltaRes.ElementCount); // el-w1 + el-d1 (el-w2 deleted)
            Assert.Equal(1, deltaRes.TypeCount);    // type-w1 preserved

            // Verify el-w1 kept its original row_id and updated Mark + geometry
            var w1Check = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT e.row_id, p.value_text, g.end_x_mm, e.type_row_id
                    FROM elements e
                    JOIN parameters p ON p.element_row_id = e.row_id
                    JOIN geometry g ON g.element_row_id = e.row_id
                    WHERE e.unique_id = 'el-w1'"
            });
            Assert.Equal(1, w1Check.RowCount);
            Assert.Equal(w1RowIdBefore, Convert.ToInt64(w1Check.Rows[0][0]));
            Assert.Equal("W-NEW", w1Check.Rows[0][1]?.ToString());
            Assert.Equal(4500.0, Convert.ToDouble(w1Check.Rows[0][2]));
            Assert.NotNull(w1Check.Rows[0][3]);

            // Verify el-w2 is gone (including its parameters)
            var w2Check = store.QuerySql(new QuerySqlRequest { Sql = "SELECT COUNT(*) FROM elements WHERE unique_id = 'el-w2'" });
            Assert.Equal(0L, Convert.ToInt64(w2Check.Rows[0][0]));

            // Verify new door el-d1 resolved host_row_id -> el-w1
            var relCheck = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT h.unique_id
                    FROM element_relations r
                    JOIN elements d ON d.row_id = r.element_row_id
                    JOIN elements h ON h.row_id = r.host_row_id
                    WHERE d.unique_id = 'el-d1'"
            });
            Assert.Equal(1, relCheck.RowCount);
            Assert.Equal("el-w1", relCheck.Rows[0][0]?.ToString());

            // Verify freshness meta updated
            var knownAfter = store.TryReadKnownState("doc-stage4-delta");
            Assert.NotNull(knownAfter);
            Assert.Equal(9, knownAfter!.PluginChangeSeq);
            Assert.True(knownAfter.DocIsModified);
        }

        [Fact]
        public void Stage4_CleanupStaleDatabases_RemovesExpiredOverCountOverSizeAndOrphanDumps()
        {
            string dbRoot = Path.Combine(_tempRoot, "cleanup-db");
            string dumpRoot = Path.Combine(_tempRoot, "cleanup-dumps");
            Directory.CreateDirectory(dbRoot);
            Directory.CreateDirectory(dumpRoot);

            var now = new DateTime(2026, 12, 22, 15, 0, 0, DateTimeKind.Utc);
            var store = new ModelDbStore(dbRoot);

            void CreateFakeDb(string docKey, int sizeBytes, TimeSpan age)
            {
                string dbPath = store.GetModelDbPath(docKey);
                Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
                File.WriteAllBytes(dbPath, new byte[sizeBytes]);
                DateTime ts = now - age;
                File.SetLastWriteTimeUtc(dbPath, ts);
                Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(dbPath)!, ts);
            }

            // 1. Expired (>7d), should be deleted
            CreateFakeDb("doc-expired", 1024, TimeSpan.FromDays(10));
            // 2. Oldest non-expired, will be evicted by maxCount=2 / sizeLimit
            CreateFakeDb("doc-old-evict", 4096, TimeSpan.FromDays(3));
            // 3. Recent, should stay
            CreateFakeDb("doc-recent", 2048, TimeSpan.FromHours(2));
            // 4. Protected active doc even if older/larger
            CreateFakeDb("doc-active", 8192, TimeSpan.FromDays(12));

            // Orphan dump >1h (deleted) vs fresh dump <1h (kept)
            string orphanDump = Path.Combine(dumpRoot, "sync_orphan.ndjson");
            File.WriteAllText(orphanDump, "{}");
            File.SetLastWriteTimeUtc(orphanDump, now - TimeSpan.FromHours(2));

            string freshDump = Path.Combine(dumpRoot, "sync_fresh.ndjson");
            File.WriteAllText(freshDump, "{}");
            File.SetLastWriteTimeUtc(freshDump, now - TimeSpan.FromMinutes(10));

            int removed = store.CleanupStaleDatabases(
                maxAge: TimeSpan.FromDays(7),
                maxCount: 2,
                maxTotalBytes: 12000,
                protectedDocKey: "doc-active",
                utcNow: now,
                dumpsDirectory: dumpRoot);

            Assert.Equal(3, removed); // doc-expired + doc-old-evict + sync_orphan.ndjson
            Assert.False(Directory.Exists(Path.GetDirectoryName(store.GetModelDbPath("doc-expired"))!));
            Assert.False(Directory.Exists(Path.GetDirectoryName(store.GetModelDbPath("doc-old-evict"))!));
            Assert.True(Directory.Exists(Path.GetDirectoryName(store.GetModelDbPath("doc-recent"))!));
            Assert.True(Directory.Exists(Path.GetDirectoryName(store.GetModelDbPath("doc-active"))!));
            Assert.False(File.Exists(orphanDump));
            Assert.True(File.Exists(freshDump));
        }
    }
}
