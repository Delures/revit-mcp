using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp
{
    public class McpServer
    {
        private const string CodeModeLead =
            "CODE MODE ACTIVE: Individual model tools are hidden to save context and eliminate round-trips. " +
            "ALWAYS prefer the built-in 'Tools' facade inside ONE execute_csharp call over writing raw Revit API " +
            "(FilteredElementCollector, OverrideGraphicSettings, Parameter.Set, doc.ExportImage, etc.) whenever one of the 16 Tools covers the step — " +
            "Tools.* already handles mm/feet unit conversion, Revit 2019-2027 API differences, and nested transactions without compilation errors. " +
            "Write raw Revit API ONLY for operations not covered by the 16 Tools. " +
            "The 16 model tools ONLY: inspect_schema, query_elements, manage_parameters, create_elements, transform_elements, " +
            "manage_dimensions, visual_override, check_intersections, inspect_element_geometry, manage_selection, inspect_family, " +
            "family_parameters, export_schedule, export_view_dxf, export_view_image, manage_documents. " +
            "If parameter names are unclear, call describe_tool(names: [...]) ONCE first instead of guessing raw Revit API or writing reflection scripts. " +
            "Example:\n" +
            "var q = Tools.Call<QueryElementsResult>(\"query_elements\", new { category = \"Walls\", level = \"Level 1\" });\n" +
            "var ids = q.Elements.Select(e => e.Id).ToList();\n" +
            "Tools.CallOrThrow(\"manage_parameters\", new { action = \"set\", elementIds = ids, parameters = new[] { new { builtInName = \"ALL_MODEL_INSTANCE_COMMENTS\", value = \"Done\" } } });\n" +
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, " +
            "recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool) " +
            "are NOT inside Tools — call them directly as MCP tools.\n";

        private const string FullModeLead =
            "MULTI-STEP BATCHING RULE: Whenever a task needs 2+ model actions (e.g. query -> filter -> update parameters -> " +
            "visual override -> select/export) or loops over elements, DO NOT call individual model tools one by one. " +
            "Batch the entire chain into ONE execute_csharp call and ALWAYS prefer the built-in 'Tools' facade over writing raw Revit API " +
            "(FilteredElementCollector, OverrideGraphicSettings, Parameter.Set, doc.ExportImage, etc.) whenever one of the 16 Tools covers a step — " +
            "Tools.* handles mm/feet unit conversion, Revit 2019-2027 API differences, and nested transactions automatically. " +
            "Write raw Revit API ONLY for operations not covered by the 16 Tools. " +
            "The 16 model tools ONLY: inspect_schema, query_elements, manage_parameters, create_elements, transform_elements, " +
            "manage_dimensions, visual_override, check_intersections, inspect_element_geometry, manage_selection, inspect_family, " +
            "family_parameters, export_schedule, export_view_dxf, export_view_image, manage_documents. " +
            "Use individual model tools only for isolated single-step requests. " +
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, " +
            "recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool) " +
            "are NOT inside Tools — call them directly as MCP tools.\n";

        private const string ToolsBehaviorNote =
            "Inside execute_csharp, omit transactionName when calling Tools.* (they manage their own transactions; wrap multiple Tools.* calls in WithTransactionGroup(\"name\", () => { ... }) for a single Undo entry). " +
            "Return an anonymous object directly (return new { ... };) or use System.Text.Json.JsonSerializer.Serialize(...) instead of Newtonsoft.Json/JsonConvert. " +
            "Every Tools call is traced in toolCalls[], Tools.ThrowOnError=true or Tools.CallOrThrow(...) enforces fail-fast behavior, and Tools.ExportViewImage automatically emits MCP image blocks.\n";

        /// <summary>Protocol sent in initialize: the agent learns batching and memory rules.</summary>
        private const string SharedMemoryInstructions =
            "You have long-term memory in Revit MCP. Every execute_csharp response carries a 'knowledge' object: " +
            "'canon' (rules that always apply) and 'lessons' (entries that matched your code or the error text). " +
            "Read them before improvising - they encode failures of this exact API.\n" +
            "When a call fails and 'knowledgeGap' is true, the failure is new to memory: call record_lesson with " +
            "symptoms = the exact exception text, appliesWhen = the scope (category, view, scale, Revit version), " +
            "cause = why it happened, rule = what to do instead.\n" +
            "Record rules for a class of tasks, never one-off project data (element ids, coordinates, GUIDs). " +
            "Similar entries are rejected with 'needs_resolution': then pass mergeInto to update the existing entry, " +
            "or distinctReason explaining why both are needed.\n" +
            "Before a non-trivial task, recall_knowledge with the task text returns the same ranked view on demand; " +
            "set rawSearch=true for an unranked audit search over all lessons (including archived) by substring.\n" +
            "Do not guess the Revit API. Before writing code that uses a type, member or overload you are not certain " +
            "about, call revit_api_lookup with the API name (for example 'Wall.Create'). It reflects the assemblies " +
            "loaded in the running Revit version and returns real signatures, [Obsolete] flags and documented exceptions.\n" +
            "On failure, read the 'diagnosis' object in the execute_csharp result: it names the API member, its documented " +
            "exceptions and targeted hints, and offers a lesson draft. Record the lesson only after the fix succeeds.\n" +
            "To try a change without keeping it, call execute_csharp with dryRun=true: every transaction is rolled back " +
            "and the result reports changes[] plus before/after measurements[] (element count, form volume, path length, " +
            "changed parameter values and formulas).\n" +
            "Pass processId on any tool call to target one Revit process for that call; select_revit_instance remains the " +
            "sticky default when several instances run.\n" +
            "manage_documents can activate an already-open document (action 'activate'), close, save or synchronize a " +
            "specific document by documentTitle, and open with activate=true. Opening a file that is already open " +
            "activates it instead of reopening it.\n" +
            "Before opening a model, call inspect_model_file with its path: it reports the Revit release the file was " +
            "saved in, the installed and running releases, and the recommended step. Open the model in the release it " +
            "was saved in: pass the matching processId to manage_documents action 'open' when that release runs, or " +
            "call launch_revit with that release first when it is installed but not running. If the release is not " +
            "installed, tell the user which release the model needs and which are installed instead of opening it " +
            "elsewhere.\n" +
            "Upgrading a model to a newer Revit is a last resort, not a convenience: it rewrites the file format and " +
            "cannot be undone once the model is saved, and it locks out colleagues on the older release. Only upgrade " +
            "when the user explicitly asked for it in this conversation and no matching release can be used. Never " +
            "decide to upgrade on your own initiative, never present the old file as unchanged if it was upgraded, and " +
            "never set allowUpgrade=true without the user's explicit consent - manage_documents 'open' refuses the " +
            "upgrade by default for exactly this reason. A model saved in a newer release than the running Revit cannot " +
            "be opened at all; report the required release instead of improvising.\n" +
            "Revit can run with zero documents open. manage_documents action 'list' then says so: create a document with " +
            "'new_project' or 'new_family' (saved to %LocalAppData%\\RevitMCP\\scratch unless savePath is given), or open a " +
            "file with 'open'. Most model tools need a document. Inside execute_csharp you can also create one with " +
            "App.Application.NewProjectDocument(...) or NewFamilyDocument(...) and then call context.UseDocument(doc) " +
            "before WithTransaction.\n" +
            "If a tool's parameters are unclear, call describe_tool with name or names to get its exact schema.\n" +
            "Document lifecycle calls (open, close, save, sync) belong in manage_documents, never inside an open " +
            "transaction or transaction group: Revit forbids them there. Creating a document is allowed in manage_documents " +
            "and, without an open transaction, in execute_csharp.";

        public static string BuildInstructions(McpToolProfile profile)
        {
            string lead = profile == McpToolProfile.Code ? CodeModeLead : FullModeLead;
            return lead + ToolsBehaviorNote + SharedMemoryInstructions;
        }

        private readonly RevitSessionRouter _router = new();
        private readonly AgentKnowledgeManager _knowledgeManager = new();
        private readonly McpToolRegistry _toolRegistry;
        private readonly McpToolContext _toolContext;
        private readonly McpToolProfile _toolProfile;
        private readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            WriteIndented = false
        };

        public McpServer(McpToolProfile toolProfile = McpToolProfile.Code)
        {
            _toolProfile = toolProfile;
            _toolRegistry = McpToolRegistry.CreateDefault();
            _toolContext = new McpToolContext(_router, _knowledgeManager, _jsonOptions);
        }

        public async Task RunAsync(CancellationToken cancellationToken = default)
        {
            var encoding = new System.Text.UTF8Encoding(false);
            using var reader = new StreamReader(Console.OpenStandardInput(), encoding);
            using var writer = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };

            while (!cancellationToken.IsCancellationRequested)
            {
                string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line == null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    var jsonNode = JsonNode.Parse(line);
                    if (jsonNode == null) continue;

                    string? method = jsonNode["method"]?.GetValue<string>();
                    var id = jsonNode["id"];

                    // Notifications have no id
                    if (id == null && method?.StartsWith("notifications/") == true)
                    {
                        continue;
                    }

                    var response = await HandleMessageAsync(method, jsonNode["params"], id, cancellationToken).ConfigureAwait(false);
                    if (response != null)
                    {
                        string respJson = JsonSerializer.Serialize(response, _jsonOptions);
                        await writer.WriteLineAsync(respJson.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    var errResponse = JsonRpcResponse.CreateError(null, JsonRpcErrorCodes.InternalError, ex.Message);
                    string respJson = JsonSerializer.Serialize(errResponse, _jsonOptions);
                    await writer.WriteLineAsync(respJson.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task<JsonRpcResponse?> HandleMessageAsync(string? method, JsonNode? parameters, JsonNode? idNode, CancellationToken cancellationToken)
        {
            object? idValue = idNode?.AsValue().GetValue<object>();

            switch (method)
            {
                case "initialize":
                    return JsonRpcResponse.Success(idValue, new
                    {
                        protocolVersion = "2024-11-05",
                        capabilities = new
                        {
                            tools = new { },
                            resources = new { }
                        },
                        serverInfo = new
                        {
                            name = "revit-mcp",
                            version = VersionInfo.Current
                        },
                        instructions = BuildInstructions(_toolProfile)
                    });

                case "ping":
                    return JsonRpcResponse.Success(idValue, new { });

                case "tools/list":
                    return JsonRpcResponse.Success(idValue, new
                    {
                        tools = _toolRegistry.GetToolsListSchema(_toolProfile)
                    });

                case "tools/call":
                    return await HandleToolCallAsync(idValue, parameters, cancellationToken).ConfigureAwait(false);

                case "resources/list":
                    return JsonRpcResponse.Success(idValue, new
                    {
                        resources = new[]
                        {
                            new
                            {
                                uri = "revit://sessions",
                                name = "Active Revit Sessions",
                                mimeType = "application/json",
                                description = "Information about running Revit instances with Revit MCP plugin loaded"
                            },
                            new
                            {
                                uri = "revit://knowledge/rules",
                                name = "Revit MCP Knowledge Base & Rules",
                                mimeType = "text/markdown",
                                description = "Aggregated lessons learned, API quirks, and best practices for developing Revit API scripts"
                            }
                        }
                    });

                case "resources/read":
                    return HandleResourceRead(idValue, parameters);

                default:
                    return JsonRpcResponse.CreateError(idValue, JsonRpcErrorCodes.MethodNotFound, $"Method '{method}' not found.");
            }
        }

        private async Task<JsonRpcResponse> HandleToolCallAsync(object? idValue, JsonNode? parameters, CancellationToken cancellationToken)
        {
            string? toolName = parameters?["name"]?.GetValue<string>();
            var args = parameters?["arguments"];

            if (string.IsNullOrEmpty(toolName))
            {
                return _toolContext.FormatMcpErrorResult(idValue, "Missing tool name.");
            }

            if (!_toolRegistry.TryGetTool(toolName, out var tool) || tool == null)
            {
                return _toolContext.FormatMcpErrorResult(idValue, $"Unknown tool '{toolName}'.");
            }

            try
            {
                int? requestedPid = null;
                if (args is JsonObject argObject &&
                    argObject.TryGetPropertyValue("processId", out JsonNode? pidNode) &&
                    pidNode != null)
                {
                    try
                    {
                        requestedPid = pidNode.GetValue<int>();
                    }
                    catch
                    {
                        return _toolContext.FormatMcpErrorResult(idValue, "processId must be an integer (Revit process ID).");
                    }

                    if (requestedPid <= 0)
                    {
                        return _toolContext.FormatMcpErrorResult(idValue, "processId must be a positive Revit process ID.");
                    }
                }

                // A per-call target overrides the sticky select_revit_instance choice for this call only.
                IDisposable? scope = requestedPid.HasValue ? _router.UseInstance(requestedPid.Value) : null;
                using (scope)
                {
                    return await tool.ExecuteAsync(_toolContext, idValue, args, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                return _toolContext.FormatMcpErrorResult(idValue, $"Tool '{toolName}' execution failed: {ex.Message}");
            }
        }

        private JsonRpcResponse HandleResourceRead(object? idValue, JsonNode? parameters)
        {
            string? uri = parameters?["uri"]?.GetValue<string>();
            if (uri == "revit://sessions")
            {
                var sessions = _router.GetActiveSessions();
                string json = JsonSerializer.Serialize(sessions, new JsonSerializerOptions { WriteIndented = true });
                return JsonRpcResponse.Success(idValue, new
                {
                    contents = new[]
                    {
                        new
                        {
                            uri = "revit://sessions",
                            mimeType = "application/json",
                            text = json
                        }
                    }
                });
            }

            if (uri == "revit://knowledge/rules")
            {
                string markdown = _knowledgeManager.GetAggregatedRules();
                return JsonRpcResponse.Success(idValue, new
                {
                    contents = new[]
                    {
                        new
                        {
                            uri = "revit://knowledge/rules",
                            mimeType = "text/markdown",
                            text = markdown
                        }
                    }
                });
            }

            return JsonRpcResponse.CreateError(idValue, JsonRpcErrorCodes.InvalidParams, $"Resource '{uri}' not found.");
        }
    }
}
