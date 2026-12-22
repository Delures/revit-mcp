using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Database;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Knowledge;
using Xunit;

namespace RevitMCP.Tests
{
    public class ModelDbStage1Tests : IDisposable
    {
        private readonly string _tempRoot;

        public ModelDbStage1Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_ModelDbTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        private string WriteDumpFile(IEnumerable<ModelDbDumpRecord> records)
        {
            string path = Path.Combine(_tempRoot, $"dump_{Guid.NewGuid():N}.ndjson");
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            foreach (var rec in records)
            {
                writer.WriteLine(JsonSerializer.Serialize(rec));
            }
            return path;
        }

        private SyncDbPluginResult CreatePluginResult(string docKey, string docTitle, string dumpPath, int lvlCount, int typeCount, int elCount)
        {
            return new SyncDbPluginResult
            {
                Success = true,
                DocKey = docKey,
                DocTitle = docTitle,
                DocPath = $@"C:\Projects\{docTitle}.rvt",
                RevitVersion = "2025",
                IsWorkshared = true,
                DumpFilePath = dumpPath,
                LevelCount = lvlCount,
                TypeCount = typeCount,
                ElementCount = elCount,
                ExportDurationMs = 12
            };
        }

        [Fact]
        public void ImportDump_CreatesSchemaPopulatesTablesAndDeletesTempDump()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));
            string dumpPath = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 101, Name = "Level 1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-2", ElementId = 102, Name = "Level 2", ElevMm = 3300 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-w1", ElementId = 201, IsType = true, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "Generic - 200mm" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-1", ElementId = 301, IsType = false, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "Generic - 200mm", TypeUniqueId = "type-w1", LevelUniqueId = "lvl-1", WorksetName = "AR_Walls" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-2", ElementId = 302, IsType = false, Category = "Walls", CategoryId = -2000011, FamilyName = "Basic Wall", TypeName = "Generic - 200mm", TypeUniqueId = "type-w1", LevelUniqueId = "lvl-2", WorksetName = "AR_Walls" }
            });

            SyncDbResult importResult = store.ImportDump(CreatePluginResult("doc-proj-guid-1", "KR_Model", dumpPath, 2, 1, 2));

            Assert.True(importResult.Success, importResult.ErrorMessage);
            Assert.Equal(1, importResult.DbRevision);
            Assert.Equal(2, importResult.LevelCount);
            Assert.Equal(1, importResult.TypeCount);
            Assert.Equal(2, importResult.ElementCount);
            Assert.False(File.Exists(dumpPath)); // Temp dump deleted after import
            Assert.True(File.Exists(importResult.DbPath));

            // Query joined instances + levels + v_types
            QuerySqlResult query = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT e.unique_id, e.element_id, l.name AS level_name, l.elev_mm, t.type_name, e.workset_name
                    FROM elements e
                    JOIN levels l ON l.row_id = e.level_row_id
                    JOIN v_types t ON t.row_id = e.type_row_id
                    WHERE e.is_type = 0
                    ORDER BY e.element_id"
            });

            Assert.True(query.Success, query.ErrorMessage);
            Assert.Equal("KR_Model", query.DocTitle);
            Assert.Equal(1, query.DbRevision);
            Assert.Equal(2, query.RowCount);
            Assert.False(query.Truncated);
            Assert.Equal(new[] { "unique_id", "element_id", "level_name", "elev_mm", "type_name", "workset_name" }, query.Columns);
            Assert.Equal("wall-1", query.Rows[0][0]);
            Assert.Equal(301L, query.Rows[0][1]);
            Assert.Equal("Level 1", query.Rows[0][2]);
            Assert.Equal(0.0, Convert.ToDouble(query.Rows[0][3]));
            Assert.Equal("Generic - 200mm", query.Rows[0][4]);
            Assert.Equal("AR_Walls", query.Rows[0][5]);
        }

        [Fact]
        public void ImportDump_PreservesRowIdWhenElementIdChangesAfterSwc()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump1 = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 101, Name = "Level 1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-c1", ElementId = 201, IsType = true, Category = "Structural Columns", CategoryId = -2001330, FamilyName = "Concrete Column", TypeName = "400x400" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "col-stable-uid", ElementId = 500001, IsType = false, Category = "Structural Columns", CategoryId = -2001330, FamilyName = "Concrete Column", TypeName = "400x400", TypeUniqueId = "type-c1", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "col-to-delete", ElementId = 500002, IsType = false, Category = "Structural Columns", CategoryId = -2001330, FamilyName = "Concrete Column", TypeName = "400x400", TypeUniqueId = "type-c1", LevelUniqueId = "lvl-1" }
            });

            SyncDbResult r1 = store.ImportDump(CreatePluginResult("doc-swc", "SWC_Model", dump1, 1, 1, 2));
            Assert.True(r1.Success);

            QuerySqlResult before = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT row_id, element_id FROM elements WHERE unique_id = 'col-stable-uid'"
            });
            long originalRowId = Convert.ToInt64(before.Rows[0][0]);
            Assert.Equal(500001L, Convert.ToInt64(before.Rows[0][1]));

            // Simulate SWC: element_id renumbered from 500001 -> 514320, col-to-delete removed
            string dump2 = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 101, Name = "Level 1", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-c1", ElementId = 201, IsType = true, Category = "Structural Columns", CategoryId = -2001330, FamilyName = "Concrete Column", TypeName = "400x400" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "col-stable-uid", ElementId = 514320, IsType = false, Category = "Structural Columns", CategoryId = -2001330, FamilyName = "Concrete Column", TypeName = "400x400", TypeUniqueId = "type-c1", LevelUniqueId = "lvl-1" }
            });

            SyncDbResult r2 = store.ImportDump(CreatePluginResult("doc-swc", "SWC_Model", dump2, 1, 1, 1));
            Assert.True(r2.Success);
            Assert.Equal(2, r2.DbRevision);

            QuerySqlResult after = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT row_id, element_id FROM elements WHERE unique_id = 'col-stable-uid'"
            });
            Assert.Equal(1, after.RowCount);
            Assert.Equal(originalRowId, Convert.ToInt64(after.Rows[0][0])); // row_id preserved!
            Assert.Equal(514320L, Convert.ToInt64(after.Rows[0][1]));       // element_id updated!

            // Deleted element was pruned
            QuerySqlResult deleted = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT COUNT(*) FROM elements WHERE unique_id = 'col-to-delete'"
            });
            Assert.Equal(0L, Convert.ToInt64(deleted.Rows[0][0]));
        }

        [Fact]
        public void QuerySql_EnforcesLimitAndSetsTruncatedHint()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));
            var records = new List<ModelDbDumpRecord>();
            for (int i = 1; i <= 15; i++)
            {
                records.Add(new ModelDbDumpRecord
                {
                    Kind = "el",
                    UniqueId = $"el-{i}",
                    ElementId = 1000 + i,
                    IsType = false,
                    Category = "Walls",
                    CategoryId = -2000011
                });
            }

            string dump = WriteDumpFile(records);
            Assert.True(store.ImportDump(CreatePluginResult("doc-limit", "LimitModel", dump, 0, 0, 15)).Success);

            QuerySqlResult limited = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT unique_id FROM elements ORDER BY element_id",
                Limit = 5
            });

            Assert.True(limited.Success);
            Assert.Equal(5, limited.RowCount);
            Assert.True(limited.Truncated);
            Assert.False(string.IsNullOrWhiteSpace(limited.Hint));

            // CTE (WITH) query works
            QuerySqlResult cte = store.QuerySql(new QuerySqlRequest
            {
                Sql = "WITH w AS (SELECT category FROM elements WHERE is_type = 0) SELECT category, COUNT(*) AS cnt FROM w GROUP BY category"
            });
            Assert.True(cte.Success, cte.ErrorMessage);
            Assert.Equal(1, cte.RowCount);
            Assert.Equal(15L, Convert.ToInt64(cte.Rows[0][1]));
        }

        [Theory]
        [InlineData("DELETE FROM elements")]
        [InlineData("DROP TABLE elements")]
        [InlineData("INSERT INTO levels (unique_id, element_id, name, elev_mm) VALUES ('x', 1, 'X', 0)")]
        [InlineData("UPDATE elements SET category = 'Hacked'")]
        [InlineData("ATTACH DATABASE 'other.db' AS other")]
        [InlineData("PRAGMA journal_mode = DELETE")]
        [InlineData("SELECT * FROM elements; DROP TABLE elements")]
        [InlineData("/* comment */ DELETE FROM elements")]
        public void QuerySql_RejectsWriteAndAdminStatements(string maliciousSql)
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));
            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "e1", ElementId = 1, IsType = false, Category = "Walls", CategoryId = -2000011 }
            });
            Assert.True(store.ImportDump(CreatePluginResult("doc-sec", "SecModel", dump, 0, 0, 1)).Success);

            QuerySqlResult result = store.QuerySql(new QuerySqlRequest { Sql = maliciousSql });

            Assert.False(result.Success);
            Assert.Equal("READONLY_SQL_VIOLATION", result.ErrorCode);
        }

        [Fact]
        public void QuerySql_AllowsStringLiteralsContainingForbiddenWordsAndSupportsMultiDoc()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dumpA = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "a1", ElementId = 1, IsType = false, Category = "Delete Drop Zone", CategoryId = -2000011 }
            });
            string dumpB = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "b1", ElementId = 2, IsType = false, Category = "Floors", CategoryId = -2000032 }
            });

            Assert.True(store.ImportDump(CreatePluginResult("doc-A", "ModelA", dumpA, 0, 0, 1)).Success);
            Assert.True(store.ImportDump(CreatePluginResult("doc-B", "ModelB", dumpB, 0, 0, 1)).Success);

            // Default targets last synced doc (doc-B)
            QuerySqlResult defaultRes = store.QuerySql(new QuerySqlRequest { Sql = "SELECT unique_id FROM elements" });
            Assert.True(defaultRes.Success);
            Assert.Equal("doc-B", defaultRes.DocKey);
            Assert.Equal("b1", defaultRes.Rows[0][0]);

            // Explicit docKey targets doc-A, and string literal with 'Delete Drop' is allowed
            QuerySqlResult docARes = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-A",
                Sql = "SELECT unique_id FROM elements WHERE category = 'Delete Drop Zone'"
            });
            Assert.True(docARes.Success, docARes.ErrorMessage);
            Assert.Equal("doc-A", docARes.DocKey);
            Assert.Equal("a1", docARes.Rows[0][0]);
        }

        [Fact]
        public async Task McpTools_RegistrationAndLocalQuerySqlExecution()
        {
            var registry = McpToolRegistry.CreateDefault();

            // Both tools visible in Code and Full profiles
            var codeNames = registry.GetToolsListSchema(McpToolProfile.Code)
                .Cast<JsonObject>()
                .Select(o => o["name"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var fullNames = registry.GetToolsListSchema(McpToolProfile.Full)
                .Cast<JsonObject>()
                .Select(o => o["name"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains("sync_db", codeNames);
            Assert.Contains("query_sql", codeNames);
            Assert.Contains("sync_db", fullNames);
            Assert.Contains("query_sql", fullNames);

            // sync_db has processId, query_sql is LocalOnly (no processId)
            JsonObject syncSchema = registry.GetToolSchema("sync_db")!;
            JsonObject querySchema = registry.GetToolSchema("query_sql")!;
            Assert.NotNull(syncSchema["inputSchema"]?["properties"]?["processId"]);
            Assert.Null(querySchema["inputSchema"]?["properties"]?["processId"]);

            // Execute QuerySqlTool directly against a pre-imported store
            var store = new ModelDbStore(Path.Combine(_tempRoot, "mcp-db"));
            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "l1", ElementId = 10, Name = "L1", ElevMm = 0 }
            });
            store.ImportDump(CreatePluginResult("doc-mcp", "McpModel", dump, 1, 0, 0));

            var context = new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(Path.Combine(_tempRoot, "knowledge")),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                modelDbStore: store);

            Assert.True(registry.TryGetTool("query_sql", out IMcpTool? tool));
            var resp = await tool!.ExecuteAsync(
                context,
                1,
                JsonNode.Parse("""{"sql": "SELECT name, elev_mm FROM levels"}"""),
                CancellationToken.None);

            Assert.Null(resp.Error);
            string serialized = JsonSerializer.Serialize(resp.Result);
            Assert.Contains("L1", serialized);
            Assert.Contains("\"isError\":false", serialized);
        }
    }
}
