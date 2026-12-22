using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP.Cli.Database;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    public class ModelDbStage2BAnd3Tests : IDisposable
    {
        private readonly string _tempRoot;

        public ModelDbStage2BAnd3Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_Stage2B3Tests_" + Guid.NewGuid().ToString("N"));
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

        private SyncDbPluginResult CreatePluginResult(string docKey, string dumpPath, bool includeLinks = false)
        {
            return new SyncDbPluginResult
            {
                Success = true,
                DocKey = docKey,
                DocTitle = "HostModel",
                DocPath = @"C:\Projects\HostModel.rvt",
                RevitVersion = "2025",
                IsWorkshared = true,
                DumpFilePath = dumpPath,
                IncludeParams = true,
                IncludeLinks = includeLinks,
                ExportDurationMs = 10
            };
        }

        [Fact]
        public void Stage2B_TwoInstancesOfSameLinkDoNotCollideOnUniqueId()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                // Two instances of the same linked RVT file
                new ModelDbDumpRecord { Kind = "lnk", UniqueId = "lnk-inst-1", ElementId = 801, Name = "АР_Секция1.rvt : 1", DocTitle = "АР_Секция1", DocPath = @"C:\Links\АР_Секция1.rvt", IsLoaded = true },
                new ModelDbDumpRecord { Kind = "lnk", UniqueId = "lnk-inst-2", ElementId = 802, Name = "АР_Секция1.rvt : 2", DocTitle = "АР_Секция1", DocPath = @"C:\Links\АР_Секция1.rvt", IsLoaded = true },

                // Host level + host wall
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "shared-lvl-uid", ElementId = 101, Name = "Host L1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "shared-wall-uid", ElementId = 301, IsType = false, Category = "Стены", CategoryId = -2000011, LevelUniqueId = "shared-lvl-uid" },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = -1001203, Name = "Марка", BuiltInParam = "ALL_MODEL_MARK", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001203, ValueText = "Host-W1" },

                // Link 1 level + wall (same UniqueId as host and link 2!)
                new ModelDbDumpRecord { Kind = "lvl", LinkUniqueId = "lnk-inst-1", UniqueId = "shared-lvl-uid", ElementId = 101, Name = "Link1 L1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", LinkUniqueId = "lnk-inst-1", UniqueId = "shared-wall-uid", ElementId = 301, IsType = false, Category = "Стены", CategoryId = -2000011, LevelUniqueId = "shared-lvl-uid" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001203, ValueText = "Link1-W1" },

                // Link 2 level + wall (same UniqueId!)
                new ModelDbDumpRecord { Kind = "lvl", LinkUniqueId = "lnk-inst-2", UniqueId = "shared-lvl-uid", ElementId = 101, Name = "Link2 L1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", LinkUniqueId = "lnk-inst-2", UniqueId = "shared-wall-uid", ElementId = 301, IsType = false, Category = "Стены", CategoryId = -2000011, LevelUniqueId = "shared-lvl-uid" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1001203, ValueText = "Link2-W1" }
            });

            SyncDbResult res = store.ImportDump(CreatePluginResult("doc-links", dump, includeLinks: true));
            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(2, res.LinkCount);
            Assert.Equal(3, res.LevelCount);
            Assert.Equal(3, res.ElementCount);

            QuerySqlResult q = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT p.link_row_id, COALESCE(l.name, 'HOST') AS source, p.value_text
                    FROM v_element_params p
                    LEFT JOIN links l ON l.link_row_id = p.link_row_id
                    WHERE p.param_name = 'Марка'
                    ORDER BY p.link_row_id"
            });

            Assert.True(q.Success, q.ErrorMessage);
            Assert.Equal(3, q.RowCount);
            Assert.Equal(0L, Convert.ToInt64(q.Rows[0][0]));
            Assert.Equal("HOST", q.Rows[0][1]);
            Assert.Equal("Host-W1", q.Rows[0][2]);
            Assert.Equal("АР_Секция1.rvt : 1", q.Rows[1][1]);
            Assert.Equal("Link1-W1", q.Rows[1][2]);
            Assert.Equal("АР_Секция1.rvt : 2", q.Rows[2][1]);
            Assert.Equal("Link2-W1", q.Rows[2][2]);
        }

        [Fact]
        public void Stage3_StageSqlAuthorizerBlocksUnauthorizedOpsAndAllowsDiffQuery()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "w1", ElementId = 301, IsType = false, Category = "Стены", CategoryId = -2000011 },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = 10002, Name = "ADSK_Марка", Guid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = 10002, ValueText = "" }
            });
            Assert.True(store.ImportDump(CreatePluginResult("doc-stg", dump)).Success);

            // 1. Valid stage_sql reading from model.v_element_params and writing to staged_param_updates
            StageSqlResult stgRes = store.StageSql(new StageSqlRequest
            {
                Sql = @"
                    INSERT OR REPLACE INTO staged_param_updates (target_unique_id, param_id, new_value_text, note)
                    SELECT owner_unique_id, param_id, 'Ст-01', 'Auto mark'
                    FROM model.v_element_params
                    WHERE link_row_id = 0 AND param_name = 'ADSK_Марка';"
            });

            Assert.True(stgRes.Success, stgRes.ErrorMessage);
            Assert.Equal(1, stgRes.AffectedRows);
            Assert.Equal(1, stgRes.Pending.ParamUpdates);
            Assert.Equal(1, stgRes.Pending.TotalPending);

            // 2. Inspect diff via query_sql on v_staged_diff
            QuerySqlResult diff = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT target_unique_id, param_name, old_value_text, new_value_text, status FROM v_staged_diff"
            });
            Assert.True(diff.Success, diff.ErrorMessage);
            Assert.Equal(1, diff.RowCount);
            Assert.Equal("w1", diff.Rows[0][0]);
            Assert.Equal("ADSK_Марка", diff.Rows[0][1]);
            Assert.Equal("", diff.Rows[0][2]);
            Assert.Equal("Ст-01", diff.Rows[0][3]);
            Assert.Equal("pending", diff.Rows[0][4]);

            // 3. Authorizer MUST block writes to model.*, DDL, PRAGMA, ATTACH
            string[] forbidden =
            {
                "DELETE FROM model.elements",
                "UPDATE model.parameters SET value_text = 'hacked'",
                "DROP TABLE staged_param_updates",
                "CREATE TABLE evil (id INT)",
                "PRAGMA journal_mode = DELETE",
                "ATTACH DATABASE 'evil.db' AS evil"
            };

            foreach (string badSql in forbidden)
            {
                StageSqlResult blocked = store.StageSql(new StageSqlRequest { Sql = badSql });
                Assert.False(blocked.Success, $"Expected SQL to be blocked: {badSql}");
                Assert.Equal("STAGE_SQL_NOT_AUTHORIZED", blocked.ErrorCode);
            }
        }

        [Fact]
        public void Stage3_BuildPackageAndCommitUpdatesModelDbAndRejectsLinkedElements()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lnk", UniqueId = "lnk-1", ElementId = 801, Name = "AR.rvt", IsLoaded = true },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-old", ElementId = 201, IsType = true, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "W200" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-new", ElementId = 202, IsType = true, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "W300" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "w-keep", ElementId = 301, IsType = false, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "W200", TypeUniqueId = "type-old" },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = 10002, Name = "ADSK_Марка", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = 10002, ValueText = "Old" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "w-del", ElementId = 302, IsType = false, Category = "Walls", CategoryId = -2000011, TypeUniqueId = "type-old" },
                new ModelDbDumpRecord { Kind = "p", ParamId = 10002, ValueText = "ToDel" },
                new ModelDbDumpRecord { Kind = "el", LinkUniqueId = "lnk-1", UniqueId = "linked-only-w", ElementId = 901, IsType = false, Category = "Walls", CategoryId = -2000011 }
            });
            Assert.True(store.ImportDump(CreatePluginResult("doc-commit", dump, includeLinks: true)).Success);

            // Stage: type change on w-keep, param update on w-keep, param update on w-del (should be skipped!),
            // param update on linked-only-w (should be rejected as linked_element_readonly!), delete on w-del.
            StageSqlResult stg = store.StageSql(new StageSqlRequest
            {
                Sql = @"
                    INSERT INTO staged_type_changes (target_unique_id, new_type_unique_id) VALUES ('w-keep', 'type-new');
                    INSERT INTO staged_param_updates (target_unique_id, param_id, new_value_text) VALUES ('w-keep', 10002, 'NewMark');
                    INSERT INTO staged_param_updates (target_unique_id, param_id, new_value_text) VALUES ('w-del', 10002, 'Ignored');
                    INSERT INTO staged_param_updates (target_unique_id, param_id, new_value_text) VALUES ('linked-only-w', 10002, 'Forbidden');
                    INSERT INTO staged_deletes (target_unique_id) VALUES ('w-del');"
            });
            Assert.True(stg.Success, stg.ErrorMessage);

            var applyReq = new ApplyChangesRequest
            {
                TransactionName = "Test Apply",
                DryRun = false,
                ClearApplied = true
            };

            Assert.True(store.TryBuildPendingChangesPackage(
                applyReq,
                out ApplyChangesPluginRequest? pkg,
                out string? docKey,
                out var preRejected,
                out _,
                out _));

            Assert.Equal("doc-commit", docKey);
            Assert.Single(pkg!.TypeChanges);
            Assert.Single(pkg.ParamUpdates); // Only w-keep (w-del skipped, linked-only-w rejected)
            Assert.Single(pkg.Deletes);
            Assert.Equal(2, preRejected.Count);
            Assert.Contains(preRejected, o => o.TargetUniqueId == "linked-only-w" && o.ErrorCode == "linked_element_readonly");
            Assert.Contains(preRejected, o => o.TargetUniqueId == "w-del" && o.ErrorCode == "target_scheduled_for_delete");

            // Simulate plugin execution result
            var pluginRes = new ApplyChangesPluginResult
            {
                Success = true,
                Status = "ok",
                DryRun = false,
                Summary = new ApplyChangesSummary { Applied = 3 },
                Outcomes = new List<StagedChangeOutcome>
                {
                    new StagedChangeOutcome { Queue = "type", ChangeId = pkg.TypeChanges[0].ChangeId, TargetUniqueId = "w-keep", Status = "applied" },
                    new StagedChangeOutcome { Queue = "param", ChangeId = pkg.ParamUpdates[0].ChangeId, TargetUniqueId = "w-keep", ParamId = 10002, Status = "applied" },
                    new StagedChangeOutcome { Queue = "delete", ChangeId = pkg.Deletes[0].ChangeId, TargetUniqueId = "w-del", Status = "applied" }
                },
                UpdatedTypes = new List<AppliedTypeSnapshot>
                {
                    new AppliedTypeSnapshot { TargetUniqueId = "w-keep", NewTypeUniqueId = "type-new", FamilyName = "Basic Wall", TypeName = "W300" }
                },
                UpdatedParams = new List<AppliedParamSnapshot>
                {
                    new AppliedParamSnapshot { TargetUniqueId = "w-keep", ParamId = 10002, ValueText = "NewMark", IsReadOnly = false }
                },
                DeletedUniqueIds = new List<string> { "w-del" }
            };

            // First test dryRun: nothing persisted
            var dryReq = new ApplyChangesRequest { TransactionName = "Dry", DryRun = true, ClearApplied = true };
            ApplyChangesResult dryRes = store.CommitApplyResults(docKey!, dryReq, pluginRes, preRejected);
            Assert.Equal(5, dryRes.RemainingPending.TotalPending); // All 5 remain pending!

            // Now real commit
            ApplyChangesResult finalRes = store.CommitApplyResults(docKey!, applyReq, pluginRes, preRejected);
            Assert.True(finalRes.Success);
            Assert.Equal("partial", finalRes.Status); // 1 linked_element_readonly failure
            Assert.Equal(0, finalRes.RemainingPending.TotalPending);
            Assert.Equal(2, finalRes.DbRevision);
            Assert.NotNull(finalRes.Errors);
            Assert.Contains(finalRes.Errors!, g => g.ErrorCode == "linked_element_readonly" && g.Count == 1);

            // Verify model.db was incrementally updated!
            QuerySqlResult afterKeep = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT e.type_name, p.value_text
                    FROM elements e
                    JOIN v_element_params p ON p.element_row_id = e.row_id
                    WHERE e.unique_id = 'w-keep' AND p.param_name = 'ADSK_Марка'"
            });
            Assert.True(afterKeep.Success, afterKeep.ErrorMessage);
            Assert.Equal(1, afterKeep.RowCount);
            Assert.Equal("W300", afterKeep.Rows[0][0]);
            Assert.Equal("NewMark", afterKeep.Rows[0][1]);

            QuerySqlResult afterDel = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT COUNT(*) FROM elements WHERE unique_id = 'w-del'"
            });
            Assert.Equal(0L, Convert.ToInt64(afterDel.Rows[0][0]));
        }

        [Fact]
        public void Stage3_McpRegistryRegistersStageSqlAndApplyChangesCorrectly()
        {
            var registry = McpToolRegistry.CreateDefault();
            var codeNames = registry.GetToolsListSchema(McpToolProfile.Code)
                .Cast<JsonObject>()
                .Select(o => o["name"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains("stage_sql", codeNames);
            Assert.Contains("apply_changes", codeNames);

            JsonObject stageSchema = registry.GetToolSchema("stage_sql")!;
            JsonObject applySchema = registry.GetToolSchema("apply_changes")!;
            JsonObject syncSchema = registry.GetToolSchema("sync_db")!;

            // stage_sql is LocalOnly (no processId); apply_changes has processId
            Assert.Null(stageSchema["inputSchema"]?["properties"]?["processId"]);
            Assert.NotNull(applySchema["inputSchema"]?["properties"]?["processId"]);
            Assert.NotNull(syncSchema["inputSchema"]?["properties"]?["includeLinks"]);
            Assert.NotNull(syncSchema["inputSchema"]?["properties"]?["linkNames"]);
        }

        [Fact]
        public void Stage3_BuildBatchesSplitsLargeBestEffortQueuesAndKeepsAtomicDryRunIntact()
        {
            var full = new ApplyChangesPluginRequest
            {
                ExpectedDocKey = "doc-1",
                TransactionName = "Bulk Edit",
                ErrorPolicy = "best_effort",
                DryRun = false,
                ChunkSize = 500
            };

            for (int i = 1; i <= 60; i++)
                full.TypeChanges.Add(new StagedTypeChangeItem { ChangeId = i, TargetUniqueId = $"t{i}", NewTypeUniqueId = "nt" });
            for (int i = 1; i <= 1100; i++)
                full.ParamUpdates.Add(new StagedParamUpdateItem { ChangeId = i, TargetUniqueId = $"p{i}", ParamId = 1 });
            for (int i = 1; i <= 250; i++)
                full.Deletes.Add(new StagedDeleteItem { ChangeId = i, TargetUniqueId = $"d{i}" });

            // best_effort: 60 types -> 3 batches (25+25+10), 1100 params -> 3 batches (500+500+100), 250 deletes -> 3 batches (100+100+50) = 9 batches
            var batches = ApplyChangesTool.BuildBatches(full);
            Assert.Equal(9, batches.Count);
            Assert.Equal(25, batches[0].TypeChanges.Count);
            Assert.Equal(25, batches[1].TypeChanges.Count);
            Assert.Equal(10, batches[2].TypeChanges.Count);
            Assert.Equal(500, batches[3].ParamUpdates.Count);
            Assert.Equal(500, batches[4].ParamUpdates.Count);
            Assert.Equal(100, batches[5].ParamUpdates.Count);
            Assert.Equal(100, batches[6].Deletes.Count);
            Assert.Equal(100, batches[7].Deletes.Count);
            Assert.Equal(50, batches[8].Deletes.Count);
            Assert.Contains("batch 1/9", batches[0].ActionSummary);

            // dryRun=true MUST stay as 1 batch for full rollback
            full.DryRun = true;
            Assert.Single(ApplyChangesTool.BuildBatches(full));

            // errorPolicy=atomic MUST stay as 1 batch
            full.DryRun = false;
            full.ErrorPolicy = "atomic";
            Assert.Single(ApplyChangesTool.BuildBatches(full));
        }

        [Fact]
        public void Stage3_CompactWarningsDeduplicatesMessagesAndTruncatesElementIds()
        {
            var raw = new List<ApplyChangeWarning>
            {
                new ApplyChangeWarning { Message = "Duplicate Mark", ElementIds = Enumerable.Range(1, 50).Select(x => (long)x).ToList() },
                new ApplyChangeWarning { Message = "Duplicate Mark", ElementIds = Enumerable.Range(40, 30).Select(x => (long)x).ToList() },
                new ApplyChangeWarning { Message = "Minor Notice", ElementIds = new List<long> { 1001, 1002 } }
            };

            var compacted = ApplyChangesTool.CompactWarnings(raw, maxIdsPerWarning: 15);
            Assert.Equal(2, compacted.Count);
            Assert.Equal("Duplicate Mark", compacted[0].Message);
            Assert.Equal(69, compacted[0].ElementCount); // 1..69 unique
            Assert.Equal(15, compacted[0].ElementIds!.Count);
            Assert.True(compacted[0].Truncated);

            Assert.Equal("Minor Notice", compacted[1].Message);
            Assert.Equal(2, compacted[1].ElementCount);
            Assert.Equal(2, compacted[1].ElementIds!.Count);
            Assert.False(compacted[1].Truncated);
        }
    }
}
