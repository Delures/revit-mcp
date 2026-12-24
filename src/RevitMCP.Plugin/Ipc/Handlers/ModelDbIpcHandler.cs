using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Logging;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    public class SyncDbIpcHandler : IIpcHandler, IEditModeReadOnlyHandler
    {
        private readonly IpcContext _context;

        public SyncDbIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "sync_db";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<SyncDbRequest>(request, Method, out var syncReq, out var errorResponse))
            {
                return errorResponse!;
            }

            string scopeHint = BuildSyncScopeHint(syncReq);
            string summary = !string.IsNullOrWhiteSpace(syncReq.ActionSummary)
                ? syncReq.ActionSummary!.Trim()
                : $"Sync SQLite DB ({scopeHint})";

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                "MCP",
                summary,
                (app, reportProgress) =>
                {
                    var doc = app.ActiveUIDocument?.Document;
                    if (doc == null)
                    {
                        return new SyncDbPluginResult
                        {
                            Success = false,
                            ErrorCode = "NO_ACTIVE_DOCUMENT",
                            ErrorMessage = "No active document open in Revit."
                        };
                    }

                    return SyncDbHandler.Execute(doc, syncReq, reportProgress);
                },
                res => (res.Success, (List<long>?)null, res.ErrorMessage),
                cancellationToken,
                readOnly: true).ConfigureAwait(false);
        }

        private static string BuildSyncScopeHint(SyncDbRequest req)
        {
            var parts = new List<string>();
            if (req.Categories != null && req.Categories.Count > 0)
                parts.Add(string.Join(", ", req.Categories));
            else
                parts.Add("model");

            if (req.ActiveViewOnly) parts.Add("activeView");
            if (!req.IncludeParams) parts.Add("noParams");
            else if (req.ParamNames != null && req.ParamNames.Count > 0)
                parts.Add($"params:{req.ParamNames.Count}");
            if (req.IncludeLinks) parts.Add("+links");
            if (req.IncludeViews) parts.Add("+views");
            if (req.IncludeGeometry) parts.Add("+geometry");
            if (req.IncludeRelations) parts.Add("+relations");
            return string.Join("; ", parts);
        }
    }

    public class ApplyChangesIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ApplyChangesIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "apply_changes";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ApplyChangesPluginRequest>(request, Method, out var applyReq, out var errorResponse))
            {
                return errorResponse!;
            }

            string summary = !string.IsNullOrWhiteSpace(applyReq.ActionSummary)
                ? applyReq.ActionSummary!.Trim()
                : HumanFriendlyNaming.ResolveActivitySummary(
                    null,
                    (applyReq.DryRun ? "[DryRun] " : string.Empty) + applyReq.TransactionName,
                    "apply_changes");

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                "MCP",
                summary,
                (app, reportProgress) =>
                {
                    var doc = app.ActiveUIDocument?.Document;
                    if (doc == null)
                    {
                        return new ApplyChangesPluginResult
                        {
                            Success = false,
                            Status = "error",
                            ErrorCode = "NO_ACTIVE_DOCUMENT",
                            ErrorMessage = "No active document open in Revit.",
                            DryRun = applyReq.DryRun
                        };
                    }

                    return ApplyChangesHandler.Execute(doc, applyReq, reportProgress);
                },
                res => (
                    res.Success,
                    res.AffectedElementIds,
                    res.ErrorMessage ?? (res.Status == "partial" ? $"Partial: {res.Summary?.Applied ?? 0} applied, {res.Summary?.Failed ?? 0} failed" : null)),
                cancellationToken,
                readOnly: false).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Lightweight out-of-band activity logging for local CLI tools (query_sql, stage_sql)
    /// so every database interaction is visible in Revit's AgentActivityDockablePane without touching the Revit API thread.
    /// </summary>
    public class LogActivityIpcHandler : IIpcHandler, IEditModeReadOnlyHandler
    {
        private readonly IpcContext _context;

        public LogActivityIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "log_activity";
        public bool RequiresIdleUi => false;

        public Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<LogActivityRequest>(request, Method, out var logReq, out var errorResponse))
            {
                return Task.FromResult(errorResponse!);
            }

            string agentName = string.IsNullOrWhiteSpace(logReq.AgentName) ? "MCP" : logReq.AgentName!.Trim();
            string summary = string.IsNullOrWhiteSpace(logReq.Summary) ? "SQLite operation" : logReq.Summary.Trim();
            string status = string.IsNullOrWhiteSpace(logReq.Status) ? "Success" : logReq.Status.Trim();

            try
            {
                _context.ActivityPublisher?.AddActivity(
                    agentName,
                    summary,
                    status,
                    durationMs: (long)logReq.DurationMs,
                    affectedElementIds: logReq.AffectedElementIds,
                    errorMessage: logReq.ErrorMessage);

                AuditLogger.LogAction(
                    agentName,
                    summary,
                    !string.Equals(status, "Error", StringComparison.OrdinalIgnoreCase),
                    (long)logReq.DurationMs,
                    logReq.ErrorMessage);
            }
            catch
            {
                // Best-effort UI logging only.
            }

            return Task.FromResult(JsonRpcResponse.Success(request.Id, new { ok = true }));
        }
    }
}
