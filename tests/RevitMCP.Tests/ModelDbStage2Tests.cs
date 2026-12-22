using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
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
    public class ModelDbStage2Tests : IDisposable
    {
        private readonly string _tempRoot;

        public ModelDbStage2Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_ModelDbStage2Tests_" + Guid.NewGuid().ToString("N"));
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
            var opts = new JsonSerializerOptions
            {
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            };
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            foreach (var rec in records)
            {
                writer.WriteLine(JsonSerializer.Serialize(rec, opts));
            }
            return path;
        }

        private SyncDbPluginResult CreatePluginResult(
            string docKey,
            string docTitle,
            string dumpPath,
            bool includeParams = true,
            long? activeViewId = 9001,
            string? activeViewName = "План этажа 1")
        {
            return new SyncDbPluginResult
            {
                Success = true,
                DocKey = docKey,
                DocTitle = docTitle,
                DocPath = $@"C:\Projects\{docTitle}.rvt",
                RevitVersion = "2025",
                IsWorkshared = true,
                ActiveViewId = activeViewId,
                ActiveViewName = activeViewName,
                DumpFilePath = dumpPath,
                IncludeParams = includeParams,
                ExportDurationMs = 15
            };
        }

        [Fact]
        public void ImportDump_PopulatesParamDefsParametersLookupsAndVElementParams()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dumpPath = WriteDumpFile(new[]
            {
                // Level
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 101, Name = "Этаж 01", ElevMm = 0 },

                // Lookups
                new ModelDbDumpRecord { Kind = "lkp", UniqueId = "mat-beton", ElementId = 501, LookupKind = "material", Name = "Бетон B25" },
                new ModelDbDumpRecord { Kind = "lkp", UniqueId = "phase-new", ElementId = 601, LookupKind = "phase", Name = "Новая конструкция" },
                new ModelDbDumpRecord { Kind = "lkp", UniqueId = "ws-guid-1", ElementId = 1, LookupKind = "workset", Name = "КЖ_Стены" },

                // Type + its type parameter (stored once on type)
                new ModelDbDumpRecord { Kind = "el", UniqueId = "type-w200", ElementId = 201, IsType = true, Category = "Стены", CategoryId = -2000011, FamilyName = "Базовая стена", TypeName = "ЖБ 200мм" },
                new ModelDbDumpRecord
                {
                    Kind = "pdef",
                    ParamId = 10001,
                    Name = "ADSK_Материал",
                    Guid = "11111111-2222-3333-4444-555555555555",
                    StorageType = "ElementId",
                    SpecTypeId = "autodesk.spec.aec:material-1.0.0"
                },
                // Attached to preceding element (UniqueId omitted)
                new ModelDbDumpRecord { Kind = "p", ParamId = 10001, ValueText = "Бетон B25", ValueElementId = 501, IsReadOnly = false },

                // Instance 1 + instance params (ADSK_Марка filled, Volume = 2.5 m3)
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-1", ElementId = 301, IsType = false, Category = "Стены", CategoryId = -2000011, FamilyName = "Базовая стена", TypeName = "ЖБ 200мм", TypeUniqueId = "type-w200", LevelUniqueId = "lvl-1", WorksetName = "КЖ_Стены" },
                new ModelDbDumpRecord
                {
                    Kind = "pdef",
                    ParamId = 10002,
                    Name = "ADSK_Марка",
                    Guid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
                    StorageType = "String",
                    SpecTypeId = "autodesk.spec:string-2.0.0"
                },
                new ModelDbDumpRecord { Kind = "p", ParamId = 10002, ValueText = "Ст-1", IsReadOnly = false },
                new ModelDbDumpRecord
                {
                    Kind = "pdef",
                    ParamId = -1012000,
                    Name = "Объем",
                    BuiltInParam = "HOST_VOLUME_COMPUTED",
                    StorageType = "Double",
                    SpecTypeId = "autodesk.spec.aec:volume-2.0.0",
                    UnitTypeId = "autodesk.unit.unit:cubicMeters-1.0.1",
                    UnitSymbol = "м³"
                },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1012000, ValueText = "2.50 м³", ValueNum = 2.5, IsReadOnly = true },

                // Instance 2 + empty ADSK_Марка + Volume = 3.75 m3
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-2", ElementId = 302, IsType = false, Category = "Стены", CategoryId = -2000011, FamilyName = "Базовая стена", TypeName = "ЖБ 200мм", TypeUniqueId = "type-w200", LevelUniqueId = "lvl-1", WorksetName = "КЖ_Стены" },
                new ModelDbDumpRecord { Kind = "p", ParamId = 10002, ValueText = null, IsReadOnly = false },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1012000, ValueText = "3.75 м³", ValueNum = 3.75, IsReadOnly = true }
            });

            SyncDbResult res = store.ImportDump(CreatePluginResult("doc-s2", "КЖ_Корпус1", dumpPath));

            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(1, res.LevelCount);
            Assert.Equal(1, res.TypeCount);
            Assert.Equal(2, res.ElementCount);
            Assert.Equal(3, res.LookupCount);
            Assert.Equal(3, res.ParamDefCount);
            Assert.Equal(5, res.ParameterCount); // 1 on type + 2 on wall-1 + 2 on wall-2 (no duplication of type param!)
            Assert.Equal(9001L, res.ActiveViewId);
            Assert.Equal("План этажа 1", res.ActiveViewName);

            // 1. Verify type parameter is stored ONCE in raw parameters table, yet inherited by BOTH instances in v_element_params
            QuerySqlResult rawTypeParams = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT COUNT(*) FROM parameters WHERE param_id = 10001"
            });
            Assert.Equal(1L, Convert.ToInt64(rawTypeParams.Rows[0][0]));

            QuerySqlResult inheritedParams = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT element_unique_id, owner_unique_id, param_name, value_text, value_element_id, is_type_param
                    FROM v_element_params
                    WHERE param_name = 'ADSK_Материал'
                    ORDER BY element_unique_id"
            });
            Assert.True(inheritedParams.Success, inheritedParams.ErrorMessage);
            Assert.Equal(2, inheritedParams.RowCount);
            Assert.Equal("wall-1", inheritedParams.Rows[0][0]);
            Assert.Equal("type-w200", inheritedParams.Rows[0][1]); // owner_unique_id points to the type!
            Assert.Equal("Бетон B25", inheritedParams.Rows[0][3]);
            Assert.Equal(501L, Convert.ToInt64(inheritedParams.Rows[0][4]));
            Assert.Equal(1L, Convert.ToInt64(inheritedParams.Rows[0][5])); // is_type_param = 1

            // 2. Audit empty ADSK_Марка + verify owner_unique_id = element_unique_id for instance params
            QuerySqlResult emptyMarks = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT element_unique_id, owner_unique_id, is_type_param
                    FROM v_element_params
                    WHERE param_name = 'ADSK_Марка' AND (value_text IS NULL OR value_text = '')"
            });
            Assert.True(emptyMarks.Success, emptyMarks.ErrorMessage);
            Assert.Equal(1, emptyMarks.RowCount);
            Assert.Equal("wall-2", emptyMarks.Rows[0][0]);
            Assert.Equal("wall-2", emptyMarks.Rows[0][1]);
            Assert.Equal(0L, Convert.ToInt64(emptyMarks.Rows[0][2]));

            // 3. Aggregate volume via GROUP BY + verify unit_type_id in param_defs
            QuerySqlResult volAgg = store.QuerySql(new QuerySqlRequest
            {
                Sql = @"
                    SELECT p.category, SUM(p.value_num) AS total_vol, d.unit_type_id, d.unit_symbol
                    FROM v_element_params p
                    JOIN param_defs d ON d.param_id = p.param_id
                    WHERE d.built_in_param = 'HOST_VOLUME_COMPUTED'
                    GROUP BY p.category, d.unit_type_id, d.unit_symbol"
            });
            Assert.True(volAgg.Success, volAgg.ErrorMessage);
            Assert.Equal(1, volAgg.RowCount);
            Assert.Equal("Стены", volAgg.Rows[0][0]);
            Assert.Equal(6.25, Convert.ToDouble(volAgg.Rows[0][1]), 6);
            Assert.Equal("autodesk.unit.unit:cubicMeters-1.0.1", volAgg.Rows[0][2]);
            Assert.Equal("м³", volAgg.Rows[0][3]);

            // 4. Verify lookup_elements join
            QuerySqlResult lookups = store.QuerySql(new QuerySqlRequest
            {
                Sql = "SELECT kind, name FROM lookup_elements ORDER BY kind"
            });
            Assert.True(lookups.Success, lookups.ErrorMessage);
            Assert.Equal(3, lookups.RowCount);
            Assert.Equal("material", lookups.Rows[0][0]);
            Assert.Equal("phase", lookups.Rows[1][0]);
            Assert.Equal("workset", lookups.Rows[2][0]);
        }

        [Fact]
        public void ImportDump_ReSyncWithIncludeParamsFalseClearsOldParametersAndPreservesRowIds()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump1 = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "w1", ElementId = 10, IsType = false, Category = "Walls", CategoryId = -2000011 },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = 1, Name = "Mark", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = 1, ValueText = "M1" }
            });
            Assert.True(store.ImportDump(CreatePluginResult("doc-clear", "M", dump1, includeParams: true)).Success);

            long rowIdBefore = Convert.ToInt64(store.QuerySql(new QuerySqlRequest { Sql = "SELECT row_id FROM elements WHERE unique_id = 'w1'" }).Rows[0][0]);
            Assert.Equal(1L, Convert.ToInt64(store.QuerySql(new QuerySqlRequest { Sql = "SELECT COUNT(*) FROM parameters" }).Rows[0][0]));

            // Second sync without params
            string dump2 = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "w1", ElementId = 11, IsType = false, Category = "Walls", CategoryId = -2000011 }
            });
            SyncDbResult res2 = store.ImportDump(CreatePluginResult("doc-clear", "M", dump2, includeParams: false));
            Assert.True(res2.Success, res2.ErrorMessage);
            Assert.Equal(0, res2.ParameterCount);
            Assert.Equal(0, res2.ParamDefCount);

            long rowIdAfter = Convert.ToInt64(store.QuerySql(new QuerySqlRequest { Sql = "SELECT row_id FROM elements WHERE unique_id = 'w1'" }).Rows[0][0]);
            Assert.Equal(rowIdBefore, rowIdAfter);
            Assert.Equal(0L, Convert.ToInt64(store.QuerySql(new QuerySqlRequest { Sql = "SELECT COUNT(*) FROM parameters" }).Rows[0][0]));
            Assert.Equal(0L, Convert.ToInt64(store.QuerySql(new QuerySqlRequest { Sql = "SELECT COUNT(*) FROM param_defs" }).Rows[0][0]));
        }

        [Fact]
        public async Task QuerySqlTool_UsesUnescapedUtf8CyrillicAndOmitsNullFields()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "mcp-db"));
            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "l1", ElementId = 10, Name = "Этаж 1", ElevMm = 0 }
            });
            store.ImportDump(CreatePluginResult("doc-cyr", "Модель_АР", dump));

            var context = new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(Path.Combine(_tempRoot, "knowledge")),
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    PropertyNameCaseInsensitive = true,
                    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                },
                modelDbStore: store);

            var registry = McpToolRegistry.CreateDefault();
            JsonObject syncSchema = registry.GetToolSchema("sync_db")!;
            Assert.NotNull(syncSchema["inputSchema"]?["properties"]?["includeParams"]);
            Assert.NotNull(syncSchema["inputSchema"]?["properties"]?["paramNames"]);

            Assert.True(registry.TryGetTool("query_sql", out IMcpTool? tool));
            var resp = await tool!.ExecuteAsync(
                context,
                1,
                JsonNode.Parse("""{"sql": "SELECT name FROM levels"}"""),
                CancellationToken.None);

            Assert.Null(resp.Error);

            // Serialize with the same unescaped options McpServer uses
            string outerJson = JsonSerializer.Serialize(resp, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            });

            Assert.Contains("Этаж 1", outerJson);
            Assert.Contains("Модель_АР", outerJson);
            Assert.DoesNotContain("\\u04", outerJson); // No Unicode-escaped Cyrillic!
            Assert.DoesNotContain("errorCode", outerJson); // Null fields omitted via WhenWritingNull
            Assert.DoesNotContain("errorMessage", outerJson);
            Assert.DoesNotContain("\"hint\":null", outerJson);

            // Verify McpServer instructions include SQLite routing guidance
            string instructions = McpServer.BuildInstructions(McpToolProfile.Code);
            Assert.Contains("sync_db", instructions);
            Assert.Contains("query_sql", instructions);
            Assert.Contains("v_element_params", instructions);
        }
    }
}
