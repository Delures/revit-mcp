using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Diagnostics;
using RevitMCP.Cli.Scripting;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class PingTool : IMcpTool
    {
        public string Name => "ping";
        public string Description => "Test connection to active Revit instance.";
        public object InputSchema => new
        {
            type = "object",
            properties = new { }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            var response = await client.SendRequestAsync("ping", null, cancellationToken).ConfigureAwait(false);
            string text = response.Result != null ? JsonSerializer.Serialize(response.Result) : "pong";
            return context.FormatMcpTextResult(idValue, text);
        }
    }

    public class ListRevitInstancesTool : IMcpTool
    {
        public string Name => "list_revit_instances";
        public string Description => "List all running Revit instances with version, PID, active document, and UI status. Compare revitVersion with the model's savedInVersion from inspect_model_file to pick the instance that opens a file without upgrading it. An instance with isDocumentOpen=false is still usable: create a document with manage_documents action 'new_project'/'new_family' or open one with 'open'.";
        public object InputSchema => new
        {
            type = "object",
            properties = new { }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var sessions = context.Router.GetActiveSessions();
            string json = JsonSerializer.Serialize(sessions, context.JsonOptions);
            return Task.FromResult(context.FormatMcpTextResult(idValue, json));
        }
    }

    public class SelectRevitInstanceTool : IMcpTool
    {
        public string Name => "select_revit_instance";
        public string Description => "Set the sticky default Revit instance for subsequent calls when several instances are running. First call list_revit_instances to discover the PIDs, then select one here. This selection persists across calls; to target a different instance for a single call only, pass processId on that call instead (it overrides this default without changing it).";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                processId = new
                {
                    type = "integer",
                    description = "Process ID (PID) of the Revit instance to connect to."
                }
            },
            required = new[] { "processId" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            int pid = arguments?["processId"]?.GetValue<int>() ?? 0;
            if (pid <= 0)
            {
                return Task.FromResult(context.FormatMcpErrorResult(idValue, "Valid processId is required."));
            }

            context.Router.SelectInstance(pid);
            return Task.FromResult(context.FormatMcpTextResult(idValue, $"Selected Revit instance with PID {pid}."));
        }
    }

    public class ExecuteCSharpTool : IMcpTool
    {
        public string Name => "execute_csharp";
        public string Description =>
            "Execute a C# workflow inside Revit. DO NOT use execute_csharp for full-model element/parameter scans or bulk parameter/type/delete edits — " +
            "use sync_db + query_sql (and stage_sql -> apply_changes) instead; unfiltered FilteredElementCollector + el.Parameters loops hang or crash large Revit models. " +
            "For other operations, prefer the built-in 'Tools' facade for all standard model operations " +
            "(16 Revit model tools ONLY: InspectSchema, QueryElements, ManageParameters, CreateElements, TransformElements, " +
            "ManageDimensions, VisualOverride, CheckIntersections, InspectElementGeometry, ManageSelection, InspectFamily, " +
            "FamilyParameters, ExportSchedule, ExportViewDxf, ExportViewImage, ManageDocuments). " +
            "ALWAYS prefer Tools.* (e.g. Tools.Call<QueryElementsResult>(\"query_elements\", new { category = \"Walls\" }) or Tools.QueryElements(...)) " +
            "over writing raw FilteredElementCollector / OverrideGraphicSettings / Parameter.Set code — Tools.* handles unit conversion, " +
            "Revit 2019-2027 differences, and nested transactions automatically. Call describe_tool(names: [...]) if you need parameter names, " +
            "and use raw Revit API (UIApplication, Document, UIDocument) ONLY as fallback for narrow operations not covered by SQLite Model DB or the 16 Tools. " +
            "Local/session tools (list_revit_instances, select_revit_instance, inspect_model_file, launch_revit, manage_dialogs, " +
            "sync_db, query_sql, stage_sql, apply_changes, recall_knowledge, record_lesson, knowledge_health, consolidate_knowledge, revit_api_lookup, describe_tool, get_job_status, cancel_job) " +
            "are NOT on Tools and must be called as regular MCP tools. " +
            "Every Tools call is recorded in toolCalls[] and images from Tools.ExportViewImage are returned as MCP image blocks. " +
            "By default Tools returns result objects even on failure (soft mode); set Tools.ThrowOnError=true or use Tools.CallOrThrow(...) to abort on error. " +
            "Pass inline C# via 'code' (best for short one-off snippets) OR a path to a .cs file via 'scriptPath' (best for longer/iterative scripts). " +
            "Inline 'code' is automatically saved to %TEMP%\\RevitMCP\\scripts and its path is returned in 'scriptPath' — on error or follow-up edits, " +
            "edit that file in place and re-run with 'scriptPath' instead of rewriting the whole script from scratch. " +
            "Set dryRun=true to apply the code and roll everything back: the result reports changes[] and " +
            "measurements[] (elementCount, formVolume in m3, pathLength in mm, changed family parameters) " +
            "and omits affectedElementIds because nothing survives the rollback (the ids are in changes[]). " +
            "Before writing fallback raw Revit API code, call revit_api_lookup for the real signature. " +
            "On failure, the result carries a 'diagnosis' object with the involved API member, documented exceptions and hints. " +
            "Every response also carries a 'knowledge' object ('canon' rules that always apply + 'lessons' matching your code/error); " +
            "read it before improvising. When 'knowledgeGap' is true the failure is new to memory — after the fix succeeds, " +
            "call record_lesson to persist it. Use recall_knowledge before a non-trivial task to retrieve relevant rules on demand.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                code = new
                {
                    type = "string",
                    description = "Inline C# code snippet or class (mutually exclusive with 'scriptPath'). Available: 'IRevitScriptContext context' (Doc, App, UIDoc, UseDocument, WithTransaction, WithTransactionGroup, Print, AddAffectedElements, Tools) and direct 'Tools' facade (e.g. Tools.QueryElements(...), Tools.Call<T>(\"tool_name\", new { ... }), Tools.CallOrThrow(...), Tools.ThrowOnError). Automatically saved to %TEMP%\\RevitMCP\\scripts and returned in 'scriptPath' so you can edit and re-run it on error. When no document is open, create one inside the script with App.Application.NewProjectDocument(...) or NewFamilyDocument(...) and pass it to context.UseDocument(doc) before starting a transaction."
                },
                scriptPath = new
                {
                    type = "string",
                    description = "Path to a .cs script file on disk to execute (mutually exclusive with 'code'). Use this to run scripts written to disk or to re-run an auto-saved script from a previous execute_csharp response after editing it in place. Compilation and runtime diagnostics map line numbers directly to this file."
                },
                actionSummary = new
                {
                    type = "string",
                    description = McpToolSchema.ActionSummaryDescription
                },
                agentName = new
                {
                    type = "string",
                    description = "Name of the agent executing the action (e.g. 'Claude', 'Antigravity')."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Optional name for an enclosing Revit Transaction (appears in Revit Undo history). Omit when the script uses Tools.* (they manage their own transactions), when it opens WithTransaction/new Transaction itself, or for read-only scripts. To group multiple Tools.* calls into one Undo entry, wrap them in WithTransactionGroup(\"name\", () => { ... }). Document lifecycle calls (open, close, save, sync) must not run inside it: use manage_documents instead."
                },
                arguments = new
                {
                    type = "object",
                    description = "Optional dictionary of arguments passed to the script as 'args'."
                },
                dryRun = new
                {
                    type = "boolean",
                    description =
                        "Apply the code and roll it back (default false). Every transaction opened through context.WithTransaction " +
                        "is undone; the plugin also wraps the whole script in a transaction group, so transactions opened directly " +
                        "in the code are undone too. Document lifecycle calls (open, close, save, sync) are not allowed while that " +
                        "group is open - use manage_documents for them. The result reports changes[] (added/modified/deleted elements, capped at 200) and " +
                        "measurements[] (elementCount, formVolume in m3, pathLength in mm, changed family parameter values and formulas). " +
                        "changes[] and measurements[] show whether the script touched anything."
                }
            },
            required = new[] { "actionSummary" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string? inlineCode = arguments?["code"]?.GetValue<string>();
            string? scriptPathArg = arguments?["scriptPath"]?.GetValue<string>();
            bool hasCode = !string.IsNullOrWhiteSpace(inlineCode);
            bool hasScriptPath = !string.IsNullOrWhiteSpace(scriptPathArg);

            if (hasCode && hasScriptPath)
            {
                return context.FormatMcpErrorResult(idValue, "Provide either 'code' or 'scriptPath', not both.");
            }

            if (!hasCode && !hasScriptPath)
            {
                return context.FormatMcpErrorResult(idValue, "Either 'code' or 'scriptPath' is required.");
            }

            string? actionSummary = arguments?["actionSummary"]?.GetValue<string>();
            string effectiveCode;
            string? resolvedScriptPath = null;

            if (hasScriptPath)
            {
                if (!ScriptScratchStore.TryReadScriptFile(scriptPathArg!, out string fullPath, out string fileCode, out string? readError))
                {
                    return context.FormatMcpErrorResult(idValue, readError ?? "Failed to read scriptPath.");
                }

                effectiveCode = fileCode;
                resolvedScriptPath = fullPath;
            }
            else
            {
                effectiveCode = inlineCode!;
                try
                {
                    resolvedScriptPath = context.ScriptStore.SaveInlineScript(effectiveCode, actionSummary);
                }
                catch
                {
                    // Auto-saving to %TEMP% is best-effort and must never block execution.
                }
            }

            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);

            var request = new ExecuteScriptRequest
            {
                Code = effectiveCode,
                ScriptPath = resolvedScriptPath,
                ActionSummary = actionSummary,
                AgentName = arguments?["agentName"]?.GetValue<string>(),
                TransactionName = arguments?["transactionName"]?.GetValue<string>(),
                DryRun = arguments?["dryRun"]?.GetValue<bool>() ?? false
            };

            if (arguments?["arguments"] is JsonObject argObj)
            {
                request.Arguments = JsonSerializer.Deserialize<Dictionary<string, object>>(argObj.ToJsonString());
            }

            var result = await client.ExecuteCSharpAsync(request, cancellationToken).ConfigureAwait(false);
            result.ScriptPath ??= resolvedScriptPath;

            AttachKnowledge(context, effectiveCode, result);

            if (!result.Success)
            {
                result.Diagnosis = await FailureDiagnoser
                    .TryBuildAsync(context, effectiveCode, result, cancellationToken)
                    .ConfigureAwait(false);
            }

            return FormatScriptResult(context, idValue, result);
        }

        public static JsonRpcResponse FormatScriptResult(
            McpToolContext context,
            object? idValue,
            ExecuteScriptResult result)
        {
            if (result.Images != null && result.Images.Count > 0)
            {
                var content = new List<object>();
                var metadataOnlyImages = new List<ScriptImageRecord>(result.Images.Count);

                foreach (ScriptImageRecord img in result.Images)
                {
                    if (!string.IsNullOrEmpty(img.Base64Data))
                    {
                        content.Add(new
                        {
                            type = "image",
                            data = img.Base64Data,
                            mimeType = string.IsNullOrWhiteSpace(img.MimeType) ? "image/png" : img.MimeType
                        });
                    }

                    metadataOnlyImages.Add(new ScriptImageRecord
                    {
                        MimeType = img.MimeType,
                        Base64Data = null,
                        ViewName = img.ViewName,
                        Width = img.Width,
                        Height = img.Height
                    });
                }

                // Avoid mutating caller's original list/objects while stripping raw Base64 from text JSON.
                var originalImages = result.Images;
                result.Images = metadataOnlyImages;
                string json;
                try
                {
                    json = JsonSerializer.Serialize(result, context.JsonOptions);
                }
                finally
                {
                    result.Images = originalImages;
                }

                content.Add(new
                {
                    type = "text",
                    text = context.GuardTextOutput(json, "execute_csharp")
                });

                return JsonRpcResponse.Success(idValue, new
                {
                    content = content.ToArray(),
                    isError = !result.Success
                });
            }

            return context.FormatMcpTextResult(
                idValue,
                JsonSerializer.Serialize(result, context.JsonOptions),
                isError: !result.Success);
        }

        /// <summary>
        /// E4: every execute_csharp response carries the canonical rules and the lessons that matched
        /// the code or the error. Knowledge must never break the call itself.
        /// </summary>
        private static void AttachKnowledge(McpToolContext context, string code, ExecuteScriptResult result)
        {
            try
            {
                string? targetVersion = context.Router.TryGetTargetSession()?.RevitVersion;
                var retriever = new KnowledgeRetriever(context.KnowledgeManager);
                var injection = retriever.Build(code, result.Success ? null : result.ErrorMessage, null, targetVersion);

                var envelope = injection.Envelope;
                bool worthSending = envelope.Canon.Count > 0 || envelope.Lessons.Count > 0 || envelope.KnowledgeGap;
                if (worthSending)
                {
                    result.Knowledge = envelope;
                }

                if (injection.InjectedIds.Count > 0)
                {
                    context.KnowledgeManager.RecordOutcome(
                        injection.InjectedIds,
                        result.Success,
                        result.ErrorMessage,
                        code);
                }

                if (!result.Success && envelope.KnowledgeGap)
                {
                    context.KnowledgeManager.RegisterGap(result.ErrorMessage, code);
                }
            }
            catch (Exception)
            {
                // A broken knowledge file must not take down script execution.
            }
        }
    }
}
