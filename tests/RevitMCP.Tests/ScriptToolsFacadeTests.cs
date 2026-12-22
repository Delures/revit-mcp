using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class ScriptToolsFacadeTests
    {
        private static readonly HashSet<string> NonFacadeTools = new(StringComparer.OrdinalIgnoreCase)
        {
            "ping",
            "list_revit_instances",
            "select_revit_instance",
            "inspect_model_file",
            "launch_revit",
            "execute_csharp",
            "record_lesson",
            "recall_knowledge",
            "knowledge_health",
            "consolidate_knowledge",
            "revit_api_lookup",
            "describe_tool",
            "get_job_status",
            "cancel_job",
            "manage_dialogs",
            "sync_db",
            "query_sql",
            "stage_sql",
            "apply_changes"
        };

        private sealed class FakeRevitToolsFacade : RevitToolsFacadeBase
        {
            private readonly IScriptToolAwareContext _context;
            private readonly Func<string, object, object?> _handler;

            public FakeRevitToolsFacade(
                IScriptToolAwareContext context,
                Func<string, object, object?> handler)
            {
                _context = context;
                _handler = handler;
            }

            protected override object? ExecuteCore(string toolName, object request, bool throwOnError)
            {
                object? raw = _handler(toolName, request);
                bool success = ExtractSuccess(raw, out string? errorCode, out string? errorMessage);

                _context.RecordToolCall(new ScriptToolCallRecord
                {
                    Tool = toolName,
                    Success = success,
                    DurationMs = 1,
                    ErrorMessage = success ? null : errorMessage
                });

                if (!success && (throwOnError || ThrowOnError))
                {
                    throw new ScriptToolCallException(
                        toolName,
                        errorCode,
                        errorMessage ?? $"Tool '{toolName}' failed.",
                        raw);
                }

                return raw;
            }

            private static bool ExtractSuccess(object? raw, out string? errorCode, out string? errorMessage)
            {
                errorCode = null;
                errorMessage = null;
                if (raw == null) return true;

                PropertyInfo? successProp = raw.GetType().GetProperty("Success");
                if (successProp?.PropertyType == typeof(bool))
                {
                    bool ok = (bool)successProp.GetValue(raw)!;
                    if (!ok)
                    {
                        errorCode = raw.GetType().GetProperty("ErrorCode")?.GetValue(raw) as string;
                        errorMessage = raw.GetType().GetProperty("ErrorMessage")?.GetValue(raw) as string
                            ?? raw.GetType().GetProperty("Message")?.GetValue(raw) as string;
                    }
                    return ok;
                }

                return true;
            }
        }

        private sealed class ToolAwareMockScriptContext : IScriptToolAwareContext
        {
            private readonly List<string> _logs = new();
            private readonly List<long> _affected = new();
            private readonly List<WarningRecord> _warnings = new();
            private readonly List<CapturedDialogRecord> _dialogs = new();
            private readonly List<ScriptToolCallRecord> _toolCalls = new();
            private readonly List<ScriptImageRecord> _images = new();

            public ToolAwareMockScriptContext(Func<string, object, object?> handler)
            {
                Tools = new FakeRevitToolsFacade(this, handler);
            }

            public IRevitToolsFacade Tools { get; }

            public void Print(object? message) => _logs.Add(message?.ToString() ?? "null");
            public void Log(object? message) => Print(message);
            public IReadOnlyList<string> GetLogs() => _logs;

            public void AddAffectedElements(IEnumerable<long> elementIds) => _affected.AddRange(elementIds);
            public IReadOnlyList<long> GetAffectedElementIds() => _affected;

            public void AddWarning(WarningRecord warning) => _warnings.Add(warning);
            public IReadOnlyList<WarningRecord> GetWarnings() => _warnings;

            public void AddCapturedDialog(CapturedDialogRecord dialog) => _dialogs.Add(dialog);
            public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs() => _dialogs;

            public void RecordToolCall(ScriptToolCallRecord record) => _toolCalls.Add(record);
            public IReadOnlyList<ScriptToolCallRecord> GetToolCalls() => _toolCalls;

            public void AddImage(ScriptImageRecord image) => _images.Add(image);
            public IReadOnlyList<ScriptImageRecord> GetImages() => _images;
        }

        private static string FindRepoRoot()
        {
            DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "RevitMCP.sln")))
                {
                    return dir.FullName;
                }
                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException("Could not locate RevitMCP.sln from test base directory.");
        }

        private static McpToolContext CreateCliContext(string tempDir)
        {
            return new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(tempDir),
                new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                    PropertyNameCaseInsensitive = true
                });
        }

        [Fact]
        public void AllModelMcpTools_AreInScriptToolCatalog_AndOnIRevitToolsFacade()
        {
            var registry = McpToolRegistry.CreateDefault();
            var modelToolNames = registry.GetAllTools()
                .Select(t => t.Name)
                .Where(n => !NonFacadeTools.Contains(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var catalogToolNames = ScriptToolCatalog.All
                .Select(d => d.ToolName)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            Assert.Equal(modelToolNames, catalogToolNames);

            Type facadeType = typeof(IRevitToolsFacade);
            foreach (ScriptToolDescriptor descriptor in ScriptToolCatalog.All)
            {
                MethodInfo? method = facadeType.GetMethod(descriptor.FacadeMethodName);
                Assert.True(method != null, $"IRevitToolsFacade is missing method '{descriptor.FacadeMethodName}' for '{descriptor.ToolName}'.");
                Assert.Equal(descriptor.ResultType, method!.ReturnType);

                ParameterInfo[] parameters = method.GetParameters();
                Assert.Single(parameters);
                Assert.Equal(descriptor.RequestType, parameters[0].ParameterType);
                Assert.True(parameters[0].IsOptional, $"Method '{descriptor.FacadeMethodName}' parameter should be optional.");
            }
        }

        [Fact]
        public void PluginCommandRegistry_RegistersEveryCatalogTool()
        {
            string repoRoot = FindRepoRoot();
            string registryPath = Path.Combine(repoRoot, "src", "RevitMCP.Plugin", "Commands", "PluginCommandRegistry.cs");
            Assert.True(File.Exists(registryPath), $"Expected PluginCommandRegistry.cs at {registryPath}");

            string source = File.ReadAllText(registryPath);
            foreach (ScriptToolDescriptor descriptor in ScriptToolCatalog.All)
            {
                Assert.Contains($"\"{descriptor.ToolName}\"", source);
            }
        }

        [Fact]
        public void RoslynScriptEngine_CanCallTypedToolMethod_WithoutExtraUsings()
        {
            var engine = new RoslynScriptEngine();
            var context = new ToolAwareMockScriptContext((toolName, req) =>
            {
                Assert.Equal("query_elements", toolName);
                var q = Assert.IsType<QueryElementsRequest>(req);
                Assert.Equal("Walls", q.Category);
                return new QueryElementsResult
                {
                    TotalCount = 3,
                    ReturnedCount = 1,
                    Elements = new List<ElementDto>
                    {
                        new ElementDto { Id = 101, Category = "Walls", TypeName = "Basic Wall" }
                    }
                };
            });

            string code = @"
                var walls = Tools.QueryElements(new QueryElementsRequest { Category = ""Walls"" });
                return new { total = walls.TotalCount, firstId = walls.Elements[0].Id };
            ";

            ExecuteScriptResult result = engine.Execute(code, context, null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.NotNull(result.ToolCalls);
            Assert.Single(result.ToolCalls!);
            Assert.Equal("query_elements", result.ToolCalls![0].Tool);
            Assert.True(result.ToolCalls![0].Success);

            string json = JsonSerializer.Serialize(result.ReturnValue);
            using JsonDocument doc = JsonDocument.Parse(json);
            Assert.Equal(3, doc.RootElement.GetProperty("total").GetInt32());
            Assert.Equal(101, doc.RootElement.GetProperty("firstId").GetInt64());
        }

        [Fact]
        public void RoslynScriptEngine_CanCallToolByName_WithAnonymousObject()
        {
            var engine = new RoslynScriptEngine();
            QueryElementsRequest? captured = null;
            var context = new ToolAwareMockScriptContext((toolName, req) =>
            {
                Assert.Equal("query_elements", toolName);
                captured = Assert.IsType<QueryElementsRequest>(req);
                return new QueryElementsResult { TotalCount = 7, ReturnedCount = 0 };
            });

            string code = @"
                var res = Tools.Call<QueryElementsResult>(""query_elements"", new { category = ""Doors"", limit = 10 });
                return res.TotalCount;
            ";

            ExecuteScriptResult result = engine.Execute(code, context, null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.NotNull(captured);
            Assert.Equal("Doors", captured!.Category);
            Assert.Equal(10, captured.Limit);
            Assert.Equal(7, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void RoslynScriptEngine_SoftModeVsStrictMode_AndPartialTraceOnFailure()
        {
            var engine = new RoslynScriptEngine();

            // 1. Soft mode (default): failed call returns result with Success=false and continues.
            var softContext = new ToolAwareMockScriptContext((toolName, _) =>
            {
                if (toolName == "query_elements") return new QueryElementsResult { TotalCount = 1 };
                return new CreateElementsResult { Success = false, ErrorMessage = "Invalid wall base." };
            });

            string softCode = @"
                var q = Tools.QueryElements(new QueryElementsRequest { Category = ""Walls"" });
                var c = Tools.CreateElements(new CreateElementsRequest { Action = ""wall"" });
                return new { q.TotalCount, c.Success, c.ErrorMessage };
            ";

            ExecuteScriptResult softResult = engine.Execute(softCode, softContext, null);
            Assert.True(softResult.Success, softResult.ErrorMessage);
            Assert.Equal(2, softResult.ToolCalls!.Count);
            Assert.True(softResult.ToolCalls[0].Success);
            Assert.False(softResult.ToolCalls[1].Success);
            Assert.Equal("Invalid wall base.", softResult.ToolCalls[1].ErrorMessage);

            // 2. Strict mode via ThrowOnError=true & CallOrThrow: throws ScriptToolCallException
            //    and preserves partial ToolCalls trace up to the failing step.
            var strictContext = new ToolAwareMockScriptContext((toolName, _) =>
            {
                if (toolName == "query_elements") return new QueryElementsResult { TotalCount = 2 };
                return new ManageParametersResult { Success = false, ErrorMessage = "Read-only parameter." };
            });

            string strictCode = @"
                Tools.QueryElements(new QueryElementsRequest { Category = ""Walls"" });
                Tools.CallOrThrow<ManageParametersResult>(""manage_parameters"", new { action = ""set"" });
                return ""unreachable"";
            ";

            ExecuteScriptResult strictResult = engine.Execute(strictCode, strictContext, null);
            Assert.False(strictResult.Success);
            Assert.Equal("SCRIPT_EXECUTION_ERROR", strictResult.ErrorCode);
            Assert.Contains("ScriptToolCallException", strictResult.ErrorMessage);
            Assert.Contains("Read-only parameter.", strictResult.ErrorMessage);
            Assert.NotNull(strictResult.ToolCalls);
            Assert.Equal(2, strictResult.ToolCalls!.Count);
            Assert.Equal("query_elements", strictResult.ToolCalls[0].Tool);
            Assert.True(strictResult.ToolCalls[0].Success);
            Assert.Equal("manage_parameters", strictResult.ToolCalls[1].Tool);
            Assert.False(strictResult.ToolCalls[1].Success);
        }

        [Fact]
        public void ExecuteCSharpTool_FormatsScriptImages_AsMcpImageBlocks_WithoutBase64InText()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cliContext = CreateCliContext(tempDir);
                const string fakeBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJ";

                var scriptResult = new ExecuteScriptResult
                {
                    Success = true,
                    ReturnValue = new { exported = true },
                    ToolCalls = new List<ScriptToolCallRecord>
                    {
                        new ScriptToolCallRecord { Tool = "export_view_image", Success = true, DurationMs = 15 }
                    },
                    Images = new List<ScriptImageRecord>
                    {
                        new ScriptImageRecord
                        {
                            MimeType = "image/png",
                            Base64Data = fakeBase64,
                            ViewName = "Level 1",
                            Width = 1024,
                            Height = 768
                        }
                    }
                };

                JsonRpcResponse response = ExecuteCSharpTool.FormatScriptResult(cliContext, 1, scriptResult);
                Assert.NotNull(response.Result);

                JsonNode payload = JsonNode.Parse(JsonSerializer.Serialize(response.Result))!;
                JsonArray content = payload["content"]!.AsArray();
                Assert.Equal(2, content.Count);

                Assert.Equal("image", content[0]!["type"]!.GetValue<string>());
                Assert.Equal("image/png", content[0]!["mimeType"]!.GetValue<string>());
                Assert.Equal(fakeBase64, content[0]!["data"]!.GetValue<string>());

                Assert.Equal("text", content[1]!["type"]!.GetValue<string>());
                string textJson = content[1]!["text"]!.GetValue<string>();
                Assert.DoesNotContain(fakeBase64, textJson);
                Assert.Contains("\"viewName\":\"Level 1\"", textJson);
                Assert.Contains("\"toolCalls\"", textJson);

                // Original object was not mutated destructively
                Assert.Equal(fakeBase64, scriptResult.Images[0].Base64Data);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task DescribeTool_IncludesCSharpFacadeHint_ForModelToolsOnly()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cliContext = CreateCliContext(tempDir);
                var registry = McpToolRegistry.CreateDefault();
                var describe = new DescribeToolTool(registry);

                JsonNode args = JsonNode.Parse(@"{""names"": [""query_elements"", ""list_revit_instances""]}")!;
                JsonRpcResponse response = await describe.ExecuteAsync(cliContext, 42, args, CancellationToken.None);

                JsonNode wrapper = JsonNode.Parse(JsonSerializer.Serialize(response.Result))!;
                string text = wrapper["content"]![0]!["text"]!.GetValue<string>();
                JsonObject parsed = JsonNode.Parse(text)!.AsObject();
                JsonArray tools = parsed["tools"]!.AsArray();

                Assert.Equal(2, tools.Count);

                JsonObject querySchema = tools[0]!.AsObject();
                Assert.Equal("query_elements", querySchema["name"]!.GetValue<string>());
                Assert.NotNull(querySchema["csharpFacade"]);
                Assert.Equal("Tools.QueryElements", querySchema["csharpFacade"]!["method"]!.GetValue<string>());
                Assert.Equal("QueryElementsRequest", querySchema["csharpFacade"]!["requestType"]!.GetValue<string>());
                Assert.Equal("QueryElementsResult", querySchema["csharpFacade"]!["resultType"]!.GetValue<string>());

                JsonObject listSchema = tools[1]!.AsObject();
                Assert.Equal("list_revit_instances", listSchema["name"]!.GetValue<string>());
                Assert.Null(listSchema["csharpFacade"]);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void McpToolProfileResolver_RespectsPriority_AndPersistsSettings()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                string settingsPath = McpToolProfileResolver.GetSettingsFilePath(tempDir);

                // Default when nothing is set
                ResolvedToolProfile def = McpToolProfileResolver.Resolve(null, null, settingsPath);
                Assert.Equal(McpToolProfile.Code, def.Profile);
                Assert.Equal("default", def.Source);

                // Persisted settings.json takes effect when CLI/env are absent
                McpToolProfileResolver.SaveSettings(settingsPath, new McpUserSettings { ToolProfile = "full" });
                McpUserSettings loaded = McpToolProfileResolver.LoadSettings(settingsPath);
                Assert.Equal("full", loaded.ToolProfile);

                ResolvedToolProfile fromSettings = McpToolProfileResolver.Resolve(null, null, settingsPath);
                Assert.Equal(McpToolProfile.Full, fromSettings.Profile);
                Assert.Equal("settings", fromSettings.Source);

                // Environment overrides settings.json
                ResolvedToolProfile fromEnv = McpToolProfileResolver.Resolve(null, "code", settingsPath);
                Assert.Equal(McpToolProfile.Code, fromEnv.Profile);
                Assert.Equal("env", fromEnv.Source);

                // CLI flag overrides both env and settings.json
                ResolvedToolProfile fromCli = McpToolProfileResolver.Resolve("full", "code", settingsPath);
                Assert.Equal(McpToolProfile.Full, fromCli.Profile);
                Assert.Equal("cli", fromCli.Source);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task McpToolRegistry_CodeProfile_HidesModelTools_ExceptManageDocuments_WhileKeepingDescribeToolWorking()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                var registry = McpToolRegistry.CreateDefault();
                JsonNode[] schemas = registry.GetToolsListSchema(McpToolProfile.Code)
                    .Select(s => JsonNode.Parse(JsonSerializer.Serialize(s))!)
                    .ToArray();

                var visibleNames = schemas
                    .Select(s => s["name"]!.GetValue<string>())
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                Assert.Equal(21, visibleNames.Count);
                Assert.Contains("execute_csharp", visibleNames);
                Assert.Contains("sync_db", visibleNames);
                Assert.Contains("query_sql", visibleNames);
                Assert.Contains("stage_sql", visibleNames);
                Assert.Contains("apply_changes", visibleNames);
                Assert.Contains("describe_tool", visibleNames);
                Assert.Contains("get_job_status", visibleNames);
                Assert.Contains("cancel_job", visibleNames);
                Assert.Contains("manage_dialogs", visibleNames);
                Assert.Contains("manage_documents", visibleNames);
                Assert.Contains("export_view_image", visibleNames);
                Assert.Contains("revit_api_lookup", visibleNames);
                Assert.Contains("recall_knowledge", visibleNames);
                Assert.Contains("list_revit_instances", visibleNames);

                Assert.DoesNotContain("query_elements", visibleNames);
                Assert.DoesNotContain("manage_parameters", visibleNames);
                Assert.DoesNotContain("visual_override", visibleNames);
                Assert.DoesNotContain("manage_selection", visibleNames);
                Assert.DoesNotContain("create_elements", visibleNames);

                // Hidden tools remain inspectable via describe_tool
                var cliContext = CreateCliContext(tempDir);
                var describe = new DescribeToolTool(registry);
                JsonNode args = JsonNode.Parse(@"{""names"": [""query_elements"", ""visual_override""]}")!;
                JsonRpcResponse response = await describe.ExecuteAsync(cliContext, 7, args, CancellationToken.None);

                JsonNode wrapper = JsonNode.Parse(JsonSerializer.Serialize(response.Result))!;
                string text = wrapper["content"]![0]!["text"]!.GetValue<string>();
                JsonArray described = JsonNode.Parse(text)!["tools"]!.AsArray();
                Assert.Equal(2, described.Count);
                Assert.Equal("Tools.QueryElements", described[0]!["csharpFacade"]!["method"]!.GetValue<string>());
                Assert.Equal("Tools.VisualOverride", described[1]!["csharpFacade"]!["method"]!.GetValue<string>());
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void McpToolRegistry_FullProfile_AppendsMultiStepHint_ToModelTools()
        {
            var registry = McpToolRegistry.CreateDefault();
            JsonNode[] schemas = registry.GetToolsListSchema(McpToolProfile.Full)
                .Select(s => JsonNode.Parse(JsonSerializer.Serialize(s))!)
                .ToArray();

            Assert.Equal(35, schemas.Length);

            JsonNode querySchema = schemas.First(s => s["name"]!.GetValue<string>() == "query_elements");
            Assert.Contains("Tools.QueryElements", querySchema["description"]!.GetValue<string>());

            JsonNode manageDocsSchema = schemas.First(s => s["name"]!.GetValue<string>() == "manage_documents");
            Assert.DoesNotContain("Multi-step tip:", manageDocsSchema["description"]!.GetValue<string>());

            JsonNode exportImageSchema = schemas.First(s => s["name"]!.GetValue<string>() == "export_view_image");
            Assert.DoesNotContain("Multi-step tip:", exportImageSchema["description"]!.GetValue<string>());

            JsonNode listInstancesSchema = schemas.First(s => s["name"]!.GetValue<string>() == "list_revit_instances");
            Assert.DoesNotContain("Multi-step tip:", listInstancesSchema["description"]!.GetValue<string>());
        }

        [Fact]
        public void McpServer_BuildInstructions_LeadsWithProfileRule_AndExcludesLocalToolsFromFacade()
        {
            string codeInstructions = McpServer.BuildInstructions(McpToolProfile.Code);
            string fullInstructions = McpServer.BuildInstructions(McpToolProfile.Full);

            Assert.StartsWith("CODE MODE ACTIVE:", codeInstructions);
            Assert.StartsWith("MULTI-STEP BATCHING RULE:", fullInstructions);

            foreach (ScriptToolDescriptor d in ScriptToolCatalog.All)
            {
                Assert.Contains(d.ToolName, codeInstructions);
                Assert.Contains(d.ToolName, fullInstructions);
            }

            Assert.Contains("are NOT inside Tools", codeInstructions);
            Assert.Contains("recall_knowledge", codeInstructions);
            Assert.Contains("Tools.Call<QueryElementsResult>", codeInstructions);
            Assert.Contains("ALL_MODEL_INSTANCE_COMMENTS", codeInstructions);
            Assert.DoesNotContain("name = \"Comments\"", codeInstructions);
            Assert.Contains("doc.ExportImage", codeInstructions);
            Assert.Contains("FilteredElementCollector", codeInstructions);
            Assert.Contains("are NOT inside Tools", fullInstructions);
            Assert.Contains("recall_knowledge", fullInstructions);
            Assert.Contains("doc.ExportImage", fullInstructions);
            Assert.Contains("FilteredElementCollector", fullInstructions);
        }

        [Fact]
        public void RoslynScriptEngine_ContextIsTyped_AllowsLambdasWithoutCS1977()
        {
            var engine = new RoslynScriptEngine();
            var context = new ToolAwareMockScriptContext((_, _) => new QueryElementsResult { TotalCount = 1 });

            // Passing a lambda to a method/helper using `context` must compile without CS1977
            // (previously failed when `Context` / `context` was `dynamic`).
            string code = @"
                Func<IScriptExecutionContext, int> fn = c => c.GetLogs().Count;
                context.Print(""ok"");
                return fn(context);
            ";

            ExecuteScriptResult result = engine.Execute(code, context, null);

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(1, Convert.ToInt32(result.ReturnValue));
        }

        [Fact]
        public void RoslynScriptEngine_ReferenceAllowlist_BlocksThirdPartyNewtonsoftForks()
        {
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("Newtonsoft.Json"));
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("RevitAPI"));
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("RevitAPIUI"));
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("RevitMCP.Plugin"));
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("RevitMCP.Shared"));
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("System.Linq"));
            Assert.True(RoslynScriptEngine.IsAllowedScriptReference("mscorlib"));

            Assert.False(RoslynScriptEngine.IsAllowedScriptReference("ModPlus.Newtonsoft.Json"));
            Assert.False(RoslynScriptEngine.IsAllowedScriptReference("MyPlugin.Newtonsoft.Json"));
            Assert.False(RoslynScriptEngine.IsAllowedScriptReference("SomeThirdPartyAddin"));
            Assert.False(RoslynScriptEngine.IsAllowedScriptReference(null));
        }

        [Fact]
        public void RevitToolsFacadeBase_RejectsUnmappedProperty_InAnonymousObject()
        {
            var context = new ToolAwareMockScriptContext((_, _) => new VisualOverrideResult { Success = true });

            var ex = Assert.Throws<ArgumentException>(() =>
                context.Tools.Call<VisualOverrideResult>(
                    "visual_override",
                    new { action = "override_graphics", transparent = 20 }));

            Assert.Contains("transparent", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("describe_tool", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void VisualOverrideAndSelection_AcceptLongElementIds()
        {
            var context = new ToolAwareMockScriptContext((toolName, req) =>
            {
                if (toolName == "visual_override")
                {
                    var vo = Assert.IsType<VisualOverrideRequest>(req);
                    return new VisualOverrideResult { Success = true, AffectedElementIds = vo.ElementIds };
                }

                var sel = Assert.IsType<ManageSelectionRequest>(req);
                return new ManageSelectionResult { Success = true, SelectedElementIds = sel.ElementIds ?? new List<long>() };
            });

            var ids = new List<long> { 2928485L, 5000000001L };
            VisualOverrideResult voRes = context.Tools.VisualOverride(new VisualOverrideRequest
            {
                Action = "override_graphics",
                ElementIds = ids,
                Color = new ColorRgb(255, 0, 0)
            });
            ManageSelectionResult selRes = context.Tools.ManageSelection(new ManageSelectionRequest
            {
                Action = "set",
                ElementIds = ids
            });

            Assert.Equal(ids, voRes.AffectedElementIds);
            Assert.Equal(ids, selRes.SelectedElementIds);
        }

        [Fact]
        public async Task DescribeTool_IncludesReflectedRequestAndResultShapes()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                var cliContext = CreateCliContext(tempDir);
                var registry = McpToolRegistry.CreateDefault();
                var describe = new DescribeToolTool(registry);

                JsonNode args = JsonNode.Parse(@"{""names"": [""visual_override"", ""manage_parameters""]}")!;
                JsonRpcResponse response = await describe.ExecuteAsync(cliContext, 99, args, CancellationToken.None);

                JsonNode wrapper = JsonNode.Parse(JsonSerializer.Serialize(response.Result))!;
                string text = wrapper["content"]![0]!["text"]!.GetValue<string>();
                JsonArray tools = JsonNode.Parse(text)!["tools"]!.AsArray();

                JsonObject voFacade = tools[0]!["csharpFacade"]!.AsObject();
                Assert.Contains("Tools.Call<VisualOverrideResult>", voFacade["callExample"]!.GetValue<string>());
                Assert.Contains("VisualOverrideRequest", voFacade["typedExample"]!.GetValue<string>());
                Assert.Contains("ColorRgb", voFacade["requestShape"]!["VisualOverrideRequest"]!.GetValue<string>());
                Assert.NotNull(voFacade["requestShape"]!["ColorRgb"]);
                Assert.Contains("ErrorMessage", voFacade["resultShape"]!["VisualOverrideResult"]!.GetValue<string>());

                JsonObject mpFacade = tools[1]!["csharpFacade"]!.AsObject();
                Assert.Contains("ErrorMessage", mpFacade["resultShape"]!["ManageParametersResult"]!.GetValue<string>());
                Assert.NotNull(mpFacade["requestShape"]!["ParameterSpec"]);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void AllCatalogTools_InputSchemaProperties_MapToRequestDtoRecursively()
        {
            var registry = McpToolRegistry.CreateDefault();
            var mismatches = new List<string>();

            foreach (ScriptToolDescriptor descriptor in ScriptToolCatalog.All)
            {
                JsonObject? schema = registry.GetToolSchema(descriptor.ToolName);
                Assert.NotNull(schema);

                JsonObject? inputSchema = schema!["inputSchema"] as JsonObject;
                Assert.NotNull(inputSchema);

                ValidateSchemaObjectAgainstDto(
                    descriptor.ToolName,
                    inputSchema!,
                    descriptor.RequestType,
                    descriptor.ToolName,
                    depth: 0,
                    mismatches);
            }

            Assert.True(mismatches.Count == 0, "Schema-to-DTO mismatches:\n" + string.Join("\n", mismatches));
        }

        private static void ValidateSchemaObjectAgainstDto(
            string toolName,
            JsonObject schemaNode,
            Type dtoType,
            string path,
            int depth,
            List<string> mismatches)
        {
            Type unwrapped = UnwrapNullable(dtoType);
            if (IsLeafOrOpaqueDtoType(unwrapped))
            {
                return;
            }

            if (schemaNode["properties"] is not JsonObject propsNode)
            {
                return;
            }

            Dictionary<string, PropertyInfo> dtoMap = BuildJsonPropertyMap(unwrapped);

            foreach (KeyValuePair<string, JsonNode?> kv in propsNode)
            {
                string schemaKey = kv.Key;
                if (depth == 0 && string.Equals(schemaKey, "processId", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string childPath = $"{path}.{schemaKey}";
                if (!dtoMap.TryGetValue(schemaKey, out PropertyInfo? prop))
                {
                    mismatches.Add($"{toolName}: {childPath} is not mapped on {unwrapped.Name}");
                    continue;
                }

                if (kv.Value is not JsonObject propSchema)
                {
                    continue;
                }

                Type propType = UnwrapNullable(prop.PropertyType);
                if (IsLeafOrOpaqueDtoType(propType))
                {
                    continue;
                }

                string? jsonType = propSchema["type"]?.GetValue<string>();
                if (string.Equals(jsonType, "array", StringComparison.OrdinalIgnoreCase))
                {
                    Type? elemType = TryGetSequenceElementType(propType);
                    if (elemType != null && propSchema["items"] is JsonObject itemSchema)
                    {
                        ValidateArrayItemSchema(toolName, itemSchema, elemType, childPath + "[]", depth + 1, mismatches);
                    }
                }
                else if (propSchema["properties"] is JsonObject)
                {
                    ValidateSchemaObjectAgainstDto(toolName, propSchema, propType, childPath, depth + 1, mismatches);
                }
            }
        }

        private static void ValidateArrayItemSchema(
            string toolName,
            JsonObject itemSchema,
            Type elementType,
            string path,
            int depth,
            List<string> mismatches)
        {
            Type unwrapped = UnwrapNullable(elementType);
            if (IsLeafOrOpaqueDtoType(unwrapped))
            {
                return;
            }

            string? itemType = itemSchema["type"]?.GetValue<string>();
            if (string.Equals(itemType, "array", StringComparison.OrdinalIgnoreCase))
            {
                Type? innerType = TryGetSequenceElementType(unwrapped);
                if (innerType != null && itemSchema["items"] is JsonObject innerItemSchema)
                {
                    ValidateArrayItemSchema(toolName, innerItemSchema, innerType, path + "[]", depth + 1, mismatches);
                }
                return;
            }

            if (itemSchema["properties"] is JsonObject)
            {
                ValidateSchemaObjectAgainstDto(toolName, itemSchema, unwrapped, path, depth, mismatches);
            }
        }

        private static Dictionary<string, PropertyInfo> BuildJsonPropertyMap(Type dtoType)
        {
            var map = new Dictionary<string, PropertyInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (PropertyInfo prop in dtoType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                {
                    continue;
                }

                JsonIgnoreAttribute? ignore = prop.GetCustomAttribute<JsonIgnoreAttribute>();
                if (ignore != null && ignore.Condition == JsonIgnoreCondition.Always)
                {
                    continue;
                }

                string jsonName = prop.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? prop.Name;
                map[jsonName] = prop;
            }
            return map;
        }

        private static Type UnwrapNullable(Type type) => Nullable.GetUnderlyingType(type) ?? type;

        private static bool IsLeafOrOpaqueDtoType(Type type)
        {
            if (type == typeof(object) ||
                type == typeof(string) ||
                type == typeof(DateTime) ||
                type.IsPrimitive ||
                type.IsEnum ||
                typeof(JsonNode).IsAssignableFrom(type) ||
                type == typeof(JsonElement))
            {
                return true;
            }

            if (typeof(IDictionary).IsAssignableFrom(type))
            {
                return true;
            }

            if (type.IsGenericType)
            {
                Type genericDef = type.GetGenericTypeDefinition();
                if (genericDef == typeof(Dictionary<,>) ||
                    genericDef == typeof(IDictionary<,>) ||
                    genericDef == typeof(IReadOnlyDictionary<,>))
                {
                    return true;
                }
            }

            return false;
        }

        private static Type? TryGetSequenceElementType(Type type)
        {
            if (type == typeof(string))
            {
                return null;
            }

            if (type.IsArray)
            {
                return type.GetElementType();
            }

            if (type.IsGenericType)
            {
                Type genericDef = type.GetGenericTypeDefinition();
                if (genericDef == typeof(List<>) ||
                    genericDef == typeof(IList<>) ||
                    genericDef == typeof(IReadOnlyList<>) ||
                    genericDef == typeof(IEnumerable<>) ||
                    genericDef == typeof(ICollection<>))
                {
                    return type.GetGenericArguments()[0];
                }
            }

            return null;
        }

        [Fact]
        public void TransformElements_AcceptsSchemaAndFlatFields()
        {
            var captured = new List<TransformElementsRequest>();
            var context = new ToolAwareMockScriptContext((toolName, request) =>
            {
                Assert.Equal("transform_elements", toolName);
                var req = Assert.IsType<TransformElementsRequest>(request);
                captured.Add(req);
                return new TransformElementsResult { Success = true, Action = req.Action, Count = req.ElementIds.Count };
            });

            context.Tools.Call<TransformElementsResult>("transform_elements", new
            {
                action = "move",
                elementIds = new[] { 101L },
                translation = new { x = 500.0, y = 10.0, z = -20.0 }
            });

            context.Tools.Call<TransformElementsResult>("transform_elements", new
            {
                action = "rotate",
                elementIds = new[] { 101L },
                angleDegrees = 90.0,
                rotationAxisOrigin = new { x = 1.0, y = 2.0, z = 3.0 },
                rotationAxisDirection = new { x = 0.0, y = 0.0, z = 1.0 }
            });

            context.Tools.Call<TransformElementsResult>("transform_elements", new
            {
                action = "move",
                elementIds = new[] { 101L },
                dx = 500.0,
                dy = 0.0,
                dz = 0.0
            });

            Assert.Equal(3, captured.Count);

            Assert.NotNull(captured[0].Translation);
            Assert.Equal(500.0, captured[0].Translation!.X);
            Assert.Equal(10.0, captured[0].Translation!.Y);
            Assert.Equal(-20.0, captured[0].Translation!.Z);

            Assert.Equal(90.0, captured[1].AngleDegrees);
            Assert.NotNull(captured[1].RotationAxisOrigin);
            Assert.Equal(1.0, captured[1].RotationAxisOrigin!.X);
            Assert.Equal(2.0, captured[1].RotationAxisOrigin!.Y);
            Assert.Equal(3.0, captured[1].RotationAxisOrigin!.Z);
            Assert.NotNull(captured[1].RotationAxisDirection);
            Assert.Equal(0.0, captured[1].RotationAxisDirection!.X);
            Assert.Equal(0.0, captured[1].RotationAxisDirection!.Y);
            Assert.Equal(1.0, captured[1].RotationAxisDirection!.Z);

            Assert.Equal(500.0, captured[2].Dx);
            Assert.Equal(0.0, captured[2].Dy);
            Assert.Equal(0.0, captured[2].Dz);
        }

        [Fact]
        public void ExportViewImage_AcceptsSaveToDiskAndOutputPath_AndShapeFormatterShowsJsonAlias()
        {
            ExportViewImageRequest? captured = null;
            var context = new ToolAwareMockScriptContext((toolName, request) =>
            {
                Assert.Equal("export_view_image", toolName);
                captured = Assert.IsType<ExportViewImageRequest>(request);
                return new ExportViewImageResult { Success = true, ViewName = captured.ViewName ?? string.Empty };
            });

            context.Tools.Call<ExportViewImageResult>("export_view_image", new
            {
                viewName = "3D",
                saveToDisk = true,
                outputPath = "C:\\temp\\view.png"
            });

            Assert.NotNull(captured);
            Assert.Equal("3D", captured!.ViewName);
            Assert.True(captured.SaveToDisk);
            Assert.Equal("C:\\temp\\view.png", captured.OutputFilePath);

            Dictionary<string, string> shapes = ScriptDtoShapeFormatter.DescribeTypeGraph(typeof(ExportViewImageRequest));
            Assert.Contains("OutputFilePath (json: outputPath)", shapes["ExportViewImageRequest"]);
            Assert.Contains("SaveToDisk", shapes["ExportViewImageRequest"]);
        }

        [Fact]
        public void ManageDocumentsTool_SupportsEditFamilyActionAndParameters()
        {
            var registry = McpToolRegistry.CreateDefault();
            JsonObject? schema = registry.GetToolSchema("manage_documents");
            Assert.NotNull(schema);

            JsonObject props = schema!["inputSchema"]!["properties"]!.AsObject();
            string[] actions = props["action"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToArray();
            Assert.Contains("edit_family", actions);
            Assert.NotNull(props["familyName"]);
            Assert.NotNull(props["familyId"]);

            ManageDocumentsRequest? captured = null;
            var context = new ToolAwareMockScriptContext((toolName, request) =>
            {
                Assert.Equal("manage_documents", toolName);
                captured = Assert.IsType<ManageDocumentsRequest>(request);
                return new ManageDocumentsResult { Success = true, Action = captured.Action };
            });

            ManageDocumentsResult res = context.Tools.Call<ManageDocumentsResult>("manage_documents", new
            {
                action = "edit_family",
                familyName = "Single Window",
                familyId = 800493L,
                activate = true
            });

            Assert.True(res.Success);
            Assert.NotNull(captured);
            Assert.Equal("edit_family", captured!.Action);
            Assert.Equal("Single Window", captured.FamilyName);
            Assert.Equal(800493L, captured.FamilyId);
            Assert.True(captured.Activate);
        }
    }
}
