using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Diagnostics;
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
            "Execute arbitrary C# code directly inside Revit with full API access (UIApplication, Document, UIDocument), " +
            "automatic transaction management, and live activity tracking in the Revit UI. " +
            "Set dryRun=true to apply the code and roll everything back: the result reports changes[] and " +
            "measurements[] (elementCount, formVolume in m3, pathLength in mm, changed family parameters) " +
            "and omits affectedElementIds because nothing survives the rollback (the ids are in changes[]). " +
            "Before writing code for an unfamiliar API, call revit_api_lookup for the real signature. " +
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
                    description = "C# code snippet or class. Available: 'IRevitScriptContext context' (Doc, App, UIDoc, UseDocument, WithTransaction, WithTransactionGroup, Print, AddAffectedElements). When no document is open, create one inside the script with App.Application.NewProjectDocument(...) or NewFamilyDocument(...) and pass it to context.UseDocument(doc) before starting a transaction."
                },
                actionSummary = new
                {
                    type = "string",
                    description = "Brief human-readable summary of the action in the user's language (e.g. 'Creating levels and grids'). Displayed live in the Revit DockablePane."
                },
                agentName = new
                {
                    type = "string",
                    description = "Name of the agent executing the action (e.g. 'Claude', 'Antigravity')."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Optional name for an enclosing Revit Transaction (appears in Revit Undo history). Omit if the script manages its own transactions or performs read-only operations. Document lifecycle calls (open, close, save, sync) must not run inside it: use manage_documents instead."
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
            required = new[] { "code" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);

            string? code = arguments?["code"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(code))
            {
                return context.FormatMcpErrorResult(idValue, "Code cannot be empty.");
            }

            var request = new ExecuteScriptRequest
            {
                Code = code,
                ActionSummary = arguments?["actionSummary"]?.GetValue<string>(),
                AgentName = arguments?["agentName"]?.GetValue<string>(),
                TransactionName = arguments?["transactionName"]?.GetValue<string>(),
                DryRun = arguments?["dryRun"]?.GetValue<bool>() ?? false
            };

            if (arguments?["arguments"] is JsonObject argObj)
            {
                request.Arguments = JsonSerializer.Deserialize<Dictionary<string, object>>(argObj.ToJsonString());
            }

            var result = await client.ExecuteCSharpAsync(request, cancellationToken).ConfigureAwait(false);

            AttachKnowledge(context, code, result);

            if (!result.Success)
            {
                result.Diagnosis = await FailureDiagnoser
                    .TryBuildAsync(context, code, result, cancellationToken)
                    .ConfigureAwait(false);

                string failureJson = JsonSerializer.Serialize(result, context.JsonOptions);
                return context.FormatMcpTextResult(idValue, failureJson, isError: true);
            }

            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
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
