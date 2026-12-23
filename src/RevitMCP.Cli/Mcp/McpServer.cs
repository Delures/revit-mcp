using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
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
            "For reading/searching/auditing the model or bulk parameter/type/delete edits, use the SQLite Model DB tools FIRST (sync_db -> query_sql / stage_sql -> apply_changes) — see the rule below. " +
            "For other model operations (creation, geometry, visual overrides, exports, documents, or narrow API lookups not in model.db), " +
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
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, manage_dialogs, " +
            "sync_db, query_sql, stage_sql, apply_changes, recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool, get_job_status, cancel_job) " +
            "are NOT inside Tools — call them directly as MCP tools.\n";

        private const string FullModeLead =
            "MULTI-STEP BATCHING RULE: For reading/searching/auditing the model or bulk parameter/type/delete edits, use the SQLite Model DB tools FIRST (sync_db -> query_sql / stage_sql -> apply_changes) — see the rule below. " +
            "Whenever a task needs 2+ other model actions (e.g. create -> transform -> visual override -> select/export) or loops over elements, DO NOT call individual model tools one by one. " +
            "Batch the entire chain into ONE execute_csharp call and ALWAYS prefer the built-in 'Tools' facade over writing raw Revit API " +
            "(FilteredElementCollector, OverrideGraphicSettings, Parameter.Set, doc.ExportImage, etc.) whenever one of the 16 Tools covers a step — " +
            "Tools.* handles mm/feet unit conversion, Revit 2019-2027 API differences, and nested transactions automatically. " +
            "Write raw Revit API ONLY for operations not covered by the 16 Tools. " +
            "The 16 model tools ONLY: inspect_schema, query_elements, manage_parameters, create_elements, transform_elements, " +
            "manage_dimensions, visual_override, check_intersections, inspect_element_geometry, manage_selection, inspect_family, " +
            "family_parameters, export_schedule, export_view_dxf, export_view_image, manage_documents. " +
            "Use individual model tools only for isolated single-step requests. " +
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, manage_dialogs, " +
            "sync_db, query_sql, stage_sql, apply_changes, recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool, get_job_status, cancel_job) " +
            "are NOT inside Tools — call them directly as MCP tools.\n";

        private const string ModelDbInstructions =
            "MODEL READING, AUDIT & BULK EDITS — USE SQLite Model DB FIRST (sync_db + query_sql / stage_sql -> apply_changes): " +
            "0) If your MCP client uses on-demand tool loading, ALWAYS load all four SQLite Model DB tools together (sync_db, query_sql, stage_sql, apply_changes) whenever working with model.db — never fall back to execute_csharp just because stage_sql/apply_changes are not loaded yet. " +
            "1) For searching elements, counting/grouping, checking empty or duplicate parameter values, finding parameter references across the model, or auditing host + linked models, " +
            "ALWAYS use sync_db (narrowed with categories/activeViewOnly/paramNames/includeLinks on large models) + query_sql instead of scanning the model in execute_csharp. " +
            "2) For bulk parameter updates, type changes, or element deletions, use stage_sql -> inspect v_staged_diff via query_sql -> apply_changes (supports onlyEmpty=true, automatic 500-item batching, worksharing OwnedByOtherUser guard, and dryRun=true) " +
            "instead of writing C# parameter loops in execute_csharp. Use owner_unique_id from v_element_params as target_unique_id and filter link_row_id = 0 (linked elements are ReadOnly). " +
            "3) NEVER run unfiltered full-model scans in execute_csharp (e.g. FilteredElementCollector(doc).WhereElementIsNotElementType() iterating el.Parameters across all elements) — " +
            "on large models this hangs or crashes Revit. When you need Revit API metadata not stored in model.db (such as WorksharingUtils.GetWorksharingTooltipInfo, geometry, or view properties), " +
            "restrict execute_csharp strictly to the specific narrow category or exact ElementIds obtained from query_sql.\n";

        private const string ToolsBehaviorNote =
            "Inside execute_csharp, pass inline 'code' for short one-off snippets or 'scriptPath' to run a .cs file from disk. " +
            "Every inline 'code' call is auto-saved to %TEMP%\\RevitMCP\\scripts and its path is returned in 'scriptPath': on error or follow-up edits, edit that file in place and re-run execute_csharp(scriptPath: ...) instead of rewriting the whole script. " +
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
            "saved in, worksharing metadata (workshared, worksharingRole: 'non_workshared'/'central'/'local', centralModelPath), " +
            "the installed and running releases, and the recommended step. Open the model in the release it " +
            "was saved in: pass the matching processId to manage_documents action 'open' when that release runs, or " +
            "call launch_revit with that release first when it is installed but not running. If the release is not " +
            "installed, tell the user which release the model needs and which are installed instead of opening it " +
            "elsewhere.\n" +
            "Workshared models: never open a workshared CENTRAL model directly unless the user explicitly asked for it " +
            "(manage_documents 'open' refuses direct central open by default with CENTRAL_MODEL_REQUIRES_MODE). " +
            "Instead, pass createLocal=true (and optional localPath) to create and open a local copy, or detachMode " +
            "('preserve_worksets'/'discard_worksets') for isolated work. In a local copy of a workshared model, " +
            "action 'save' saves only the local file, whereas 'sync_with_central' pushes changes to central and " +
            "relinquishes borrowed elements — call 'sync_with_central' only when the user explicitly asks to synchronize.\n" +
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
            "and, without an open transaction, in execute_csharp.\n" +
            "Long pauses are normal in Revit: opening, creating, saving, upgrading, or synchronizing large projects " +
            "(or heavy scripts/regeneration) can keep the UI thread busy without firing Idling for up to ~10 minutes. " +
            "Do not assume Revit is frozen or dead just because uiState is 'Busy'/'Processing' or lastIdlingUtc is " +
            "several minutes old — poll ping or list_revit_instances patiently instead of retrying aggressively or " +
            "restarting Revit. If a tool call returns status 'running' with a jobId, wait with get_job_status " +
            "(do not cancel it unless the user asked).\n" +
            "When Revit reports uiState='ModalActive', Revit UI is blocked by a modal dialog, or a tool/launch_revit/get_job_status " +
            "returns status='modal_blocked' with dialogs/activeDialogs, call manage_dialogs with action='inspect' or action='click' " +
            "(runs out-of-process, works while ExternalEvent is blocked). Safe informational dialogs (e.g. Coordination Review or " +
            "single OK/Close notices) can be dismissed with manage_dialogs action='click', then resume with get_job_status(jobId) " +
            "or list_revit_instances. For any button flagged isDangerous=true (Delete, Save, Overwrite, Upgrade, etc.), show the " +
            "dialog text to the user and ask for explicit consent before passing confirmDangerous=true.";

        public static string BuildInstructions(McpToolProfile profile)
        {
            string lead = profile == McpToolProfile.Code ? CodeModeLead : FullModeLead;
            return lead + ModelDbInstructions + ToolsBehaviorNote + SharedMemoryInstructions;
        }

        private readonly RevitSessionRouter _router;
        private readonly AgentKnowledgeManager _knowledgeManager;
        private readonly McpJobManager _jobManager;
        private readonly McpToolRegistry _toolRegistry;
        private readonly McpToolContext _toolContext;
        private readonly McpToolProfile _toolProfile;
        private readonly TimeSpan _syncToolThreshold;
        private readonly TimeSpan _progressInterval;
        private readonly SemaphoreSlim _stdoutLock = new(1, 1);
        private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRequests = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<long, Task> _inflightTasks = new();
        private long _taskSeq;

        private readonly JsonSerializerOptions _jsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        };

        public McpServer(McpToolProfile toolProfile = McpToolProfile.Code)
            : this(toolProfile, null, null, null, null, null)
        {
        }

        public McpServer(
            McpToolProfile toolProfile,
            McpToolRegistry? toolRegistry,
            RevitSessionRouter? router = null,
            McpJobManager? jobManager = null,
            TimeSpan? syncToolThreshold = null,
            TimeSpan? progressInterval = null)
        {
            _toolProfile = toolProfile;
            _router = router ?? new RevitSessionRouter();
            _knowledgeManager = new AgentKnowledgeManager();
            _syncToolThreshold = syncToolThreshold ?? McpJobManager.DefaultSyncThreshold;
            _progressInterval = progressInterval ?? TimeSpan.FromSeconds(3);
            _jobManager = jobManager ?? new McpJobManager(_syncToolThreshold);
            _toolRegistry = toolRegistry ?? McpToolRegistry.CreateDefault(_jobManager);
            _toolContext = new McpToolContext(_router, _knowledgeManager, _jsonOptions);
            _toolContext.ScriptStore.TryCleanupIfDue();
            _toolContext.ModelDbStore.TryCleanupIfDue();
            _toolContext.OutputGuard.TryCleanupIfDue();
        }

        public McpJobManager JobManager => _jobManager;

        public async Task RunAsync(CancellationToken cancellationToken = default)
        {
            var encoding = new System.Text.UTF8Encoding(false);
            using var reader = new StreamReader(Console.OpenStandardInput(), encoding);
            using var writer = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = true };
            await RunAsync(reader, writer, cancellationToken).ConfigureAwait(false);
        }

        public async Task RunAsync(TextReader reader, TextWriter writer, CancellationToken cancellationToken = default)
        {
            try
            {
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

                    JsonNode? jsonNode;
                    try
                    {
                        jsonNode = JsonNode.Parse(line);
                    }
                    catch (Exception ex)
                    {
                        var parseErr = JsonRpcResponse.CreateError(null, JsonRpcErrorCodes.ParseError, ex.Message);
                        await WriteJsonLineAsync(writer, parseErr, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (jsonNode == null) continue;

                    string? method = jsonNode["method"]?.GetValue<string>();
                    JsonNode? idNode = jsonNode["id"];
                    JsonNode? paramsNode = jsonNode["params"];

                    // Notifications have no id
                    if (idNode == null)
                    {
                        if (string.Equals(method, "notifications/cancelled", StringComparison.OrdinalIgnoreCase))
                        {
                            string? cancelId = NormalizeIdKey(paramsNode?["requestId"]);
                            if (cancelId != null && _activeRequests.TryGetValue(cancelId, out var activeCts))
                            {
                                try { activeCts.Cancel(); } catch { }
                            }
                        }
                        continue;
                    }

                    object? idValue = ParseIdValue(idNode);

                    // Keep initialize synchronous so server metadata/instructions precede subsequent calls.
                    if (string.Equals(method, "initialize", StringComparison.Ordinal))
                    {
                        var initResp = await HandleMessageAsync(method, paramsNode, idValue, writer, cancellationToken).ConfigureAwait(false);
                        if (initResp != null)
                        {
                            await WriteJsonLineAsync(writer, initResp, cancellationToken).ConfigureAwait(false);
                        }
                        continue;
                    }

                    string? reqKey = NormalizeIdKey(idNode);
                    var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    if (reqKey != null)
                    {
                        _activeRequests[reqKey] = reqCts;
                    }

                    long seq = Interlocked.Increment(ref _taskSeq);
                    Task inflight = Task.Run(async () =>
                    {
                        try
                        {
                            var response = await HandleMessageAsync(method, paramsNode, idValue, writer, reqCts.Token).ConfigureAwait(false);
                            if (response != null && !reqCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                            {
                                await WriteJsonLineAsync(writer, response, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException) when (reqCts.IsCancellationRequested)
                        {
                            // Canceled via notifications/cancelled or server shutdown: do not emit a stale result.
                        }
                        catch (Exception ex)
                        {
                            if (!cancellationToken.IsCancellationRequested)
                            {
                                var errResponse = JsonRpcResponse.CreateError(idValue, JsonRpcErrorCodes.InternalError, ex.Message);
                                try
                                {
                                    await WriteJsonLineAsync(writer, errResponse, cancellationToken).ConfigureAwait(false);
                                }
                                catch { }
                            }
                        }
                        finally
                        {
                            if (reqKey != null)
                            {
                                _activeRequests.TryRemove(reqKey, out _);
                            }
                            reqCts.Dispose();
                            _inflightTasks.TryRemove(seq, out _);
                        }
                    }, CancellationToken.None);

                    _inflightTasks[seq] = inflight;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Normal shutdown
            }
            finally
            {
                foreach (var kvp in _activeRequests)
                {
                    try { kvp.Value.Cancel(); } catch { }
                }

                _jobManager.CancelAll();

                Task[] pending = _inflightTasks.Values.ToArray();
                if (pending.Length > 0)
                {
                    try
                    {
                        await Task.WhenAny(Task.WhenAll(pending), Task.Delay(1000)).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }

        private async Task WriteJsonLineAsync(TextWriter writer, object payload, CancellationToken cancellationToken)
        {
            string respJson = JsonSerializer.Serialize(payload, _jsonOptions);
            await _stdoutLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(respJson).ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
            }
            finally
            {
                _stdoutLock.Release();
            }
        }

        private async Task<JsonRpcResponse?> HandleMessageAsync(
            string? method,
            JsonNode? parameters,
            object? idValue,
            TextWriter writer,
            CancellationToken cancellationToken)
        {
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
                    return await HandleToolCallAsync(idValue, parameters, writer, cancellationToken).ConfigureAwait(false);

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

        private async Task<JsonRpcResponse> HandleToolCallAsync(
            object? idValue,
            JsonNode? parameters,
            TextWriter writer,
            CancellationToken cancellationToken)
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

            object? progressToken = ParseProgressToken(parameters?["_meta"]?["progressToken"]);
            CancellationTokenSource? progressCts = null;
            Task? progressTask = null;
            IDisposable? progressScope = null;

            if (progressToken != null)
            {
                var sw = Stopwatch.StartNew();
                double lastProgress = 0;
                var progressLock = new object();

                Func<double, string?, CancellationToken, Task> reporter = async (progressValue, message, ct) =>
                {
                    double monotonic;
                    lock (progressLock)
                    {
                        monotonic = progressValue > lastProgress ? progressValue : lastProgress + 0.001;
                        lastProgress = monotonic;
                    }

                    var notification = new
                    {
                        jsonrpc = "2.0",
                        method = "notifications/progress",
                        @params = new
                        {
                            progressToken,
                            progress = Math.Round(monotonic, 3),
                            message
                        }
                    };

                    await WriteJsonLineAsync(writer, notification, ct).ConfigureAwait(false);
                };

                progressScope = _toolContext.PushProgressReporter(reporter);
                progressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                CancellationToken pToken = progressCts.Token;

                if (_progressInterval > TimeSpan.Zero)
                {
                    progressTask = Task.Run(async () =>
                    {
                        try
                        {
                            while (!pToken.IsCancellationRequested)
                            {
                                await Task.Delay(_progressInterval, pToken).ConfigureAwait(false);
                                double elapsed = Math.Round(sw.Elapsed.TotalSeconds, 1);
                                await reporter(elapsed, $"Executing {toolName} ({elapsed:0.#}s elapsed)...", pToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Normal stop when tool finishes or cancels
                        }
                        catch
                        {
                            // Never fail tool execution due to progress notification write failure
                        }
                    }, CancellationToken.None);
                }
            }

            try
            {
                async Task<JsonRpcResponse> ExecuteToolWorkAsync(CancellationToken workCt)
                {
                    // A per-call target overrides the sticky select_revit_instance choice for this call only.
                    using IDisposable toolNameScope = _toolContext.PushToolName(toolName);
                    IDisposable? scope = requestedPid.HasValue ? _router.UseInstance(requestedPid.Value) : null;
                    using (scope)
                    {
                        return await tool.ExecuteAsync(_toolContext, idValue, args, workCt).ConfigureAwait(false);
                    }
                }

                // Job management and out-of-process dialog tools run directly without wrapping in a background job.
                if (string.Equals(toolName, "get_job_status", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(toolName, "cancel_job", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(toolName, "manage_dialogs", StringComparison.OrdinalIgnoreCase))
                {
                    return await ExecuteToolWorkAsync(cancellationToken).ConfigureAwait(false);
                }

                // Resolve target Revit PID for modal-dialog watch during long-running operations
                // (launch_revit watches its own newly-spawned PID internally).
                int? watchPid = null;
                long watchMainHwnd = 0;
                if (!string.Equals(toolName, "launch_revit", StringComparison.OrdinalIgnoreCase))
                {
                    var targetSession = requestedPid.HasValue
                        ? _router.GetActiveSessions().FirstOrDefault(s => s.ProcessId == requestedPid.Value)
                        : _router.TryGetTargetSession();
                    watchPid = requestedPid ?? targetSession?.ProcessId;
                    watchMainHwnd = targetSession?.MainWindowHandle ?? 0;
                }

                return await _jobManager.RunWithThresholdAsync(
                    toolName,
                    idValue,
                    _toolContext,
                    ExecuteToolWorkAsync,
                    cancellationToken,
                    _syncToolThreshold,
                    watchPid,
                    watchMainHwnd).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                string errorMessage = $"Tool '{toolName}' execution failed: {ex.Message}";
                if (ex.Message.IndexOf("modal dialog", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ex.Message.IndexOf("ModalActive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ex.Message.IndexOf("Revit UI is busy", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var session = _router.TryGetTargetSession();
                    int pid = requestedPid ?? session?.ProcessId ?? 0;
                    long mainHwnd = session?.MainWindowHandle ?? 0;
                    if (pid > 0)
                    {
                        errorMessage = ManageDialogsTool.TryAppendOpenDialogsSummary(errorMessage, pid, mainHwnd);
                    }
                }
                return _toolContext.FormatMcpErrorResult(idValue, errorMessage);
            }
            finally
            {
                if (progressCts != null)
                {
                    try { progressCts.Cancel(); } catch { }
                    if (progressTask != null)
                    {
                        try { await progressTask.ConfigureAwait(false); } catch { }
                    }
                    progressCts.Dispose();
                }

                progressScope?.Dispose();
            }
        }

        private static object? ParseIdValue(JsonNode? idNode)
        {
            if (idNode == null) return null;
            if (idNode is JsonValue jv)
            {
                if (jv.TryGetValue<long>(out long l)) return l;
                if (jv.TryGetValue<string>(out string? s)) return s;
                return jv.GetValue<object>();
            }
            return idNode.ToJsonString();
        }

        private static string? NormalizeIdKey(JsonNode? idNode)
        {
            if (idNode == null) return null;
            if (idNode is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out string? s)) return s;
                if (jv.TryGetValue<long>(out long l)) return l.ToString(CultureInfo.InvariantCulture);
                return jv.ToJsonString();
            }
            return idNode.ToJsonString();
        }

        private static object? ParseProgressToken(JsonNode? tokenNode)
        {
            if (tokenNode == null) return null;
            if (tokenNode is JsonValue jv)
            {
                if (jv.TryGetValue<string>(out string? s) && !string.IsNullOrEmpty(s)) return s;
                if (jv.TryGetValue<long>(out long l)) return l;
            }
            return null;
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
