using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Events;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Failures;
using RevitMCP.Plugin.Logging;
using RevitMCP.Plugin.Scripting;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    public class ScriptingIpcHandler : IIpcHandler, IDisposable
    {
        private readonly IpcContext _context;
        private readonly PluginCommandRegistry _commandRegistry;
        private readonly RoslynScriptEngine _scriptEngine = new();
        private SmartDialogManager? _dialogManager;

        public ScriptingIpcHandler(IpcContext context, PluginCommandRegistry? commandRegistry = null)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
            _commandRegistry = commandRegistry ?? PluginCommandRegistry.CreateDefault();
        }

        public string Method => "execute_csharp";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ExecuteScriptRequest>(request, Method, out var scriptReq, out var errorResponse))
            {
                return errorResponse!;
            }

            if (scriptReq == null || string.IsNullOrWhiteSpace(scriptReq.Code))
            {
                return JsonRpcResponse.CreateError(request.Id, JsonRpcErrorCodes.InvalidParams, "Code cannot be empty.");
            }

            string agentName = HumanFriendlyNaming.ResolveAgentName(scriptReq.AgentName);
            string summary = HumanFriendlyNaming.ResolveActivitySummary(scriptReq.ActionSummary, null, "execute_csharp");
            if (scriptReq.DryRun) summary += " (dry run, rolled back)";

            string activityId = _context.ActivityPublisher?.BeginActivity(agentName, summary, "execute_csharp") ?? string.Empty;

            List<ActivityDocumentRef>? affectedDocuments = null;

            try
            {
                object? resultObj = await _context.Dispatcher.DispatchAsync(app =>
                {
                    if (_dialogManager == null)
                    {
                        _dialogManager = new SmartDialogManager(app);
                    }

                    var scriptContext = new RevitScriptContext(
                        app,
                        scriptReq.DryRun,
                        _commandRegistry,
                        (progress, msg) => _context.ActivityPublisher?.UpdateProgress(activityId, progress, msg));
                    _dialogManager.SetActiveContext(scriptContext);

                    var changedDocs = new List<ActivityDocumentRef>();
                    var changedDocKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    EventHandler<DocumentChangedEventArgs> onDocChanged = (_, e) =>
                    {
                        try
                        {
                            if (e == null) return;
                            Document? doc = e.GetDocument();
                            if (doc == null || !doc.IsValidObject) return;
                            var added = e.GetAddedElementIds();
                            var modified = e.GetModifiedElementIds();
                            var deleted = e.GetDeletedElementIds();
                            if ((added == null || added.Count == 0) &&
                                (modified == null || modified.Count == 0) &&
                                (deleted == null || deleted.Count == 0))
                            {
                                return;
                            }

                            string key = SyncDbHandler.ResolveDocKey(doc);
                            string title = doc.Title ?? string.Empty;
                            string dedup = !string.IsNullOrEmpty(key) ? key : title;
                            if (!string.IsNullOrEmpty(dedup) && changedDocKeys.Add(dedup))
                            {
                                changedDocs.Add(new ActivityDocumentRef
                                {
                                    DocumentKey = string.IsNullOrEmpty(key) ? null : key,
                                    DocumentTitle = string.IsNullOrEmpty(title) ? null : title
                                });
                            }
                        }
                        catch
                        {
                            // Never fail script execution because of activity doc tracking.
                        }
                    };

                    app.Application.DocumentChanged += onDocChanged;
                    try
                    {
                        object? raw;

                        if (scriptReq.DryRun)
                        {
                            // A transaction group rolls back everything, including transactions
                            // that the script opened directly and committed inside the group.
                            string groupName = HumanFriendlyNaming.ResolveTransactionName(scriptReq.TransactionName, "dry run");
                            raw = scriptContext.WithTransactionGroup(groupName, () =>
                            {
                                // Preserve normal semantics: a supplied transactionName still opens
                                // the enclosing transaction the script expects to run inside.
                                if (!string.IsNullOrWhiteSpace(scriptReq.TransactionName))
                                {
                                    string txName = HumanFriendlyNaming.ResolveTransactionName(scriptReq.TransactionName);
                                    return scriptContext.WithTransaction(txName, () =>
                                    {
                                        return _scriptEngine.Execute(scriptReq.Code, scriptContext, scriptReq.Arguments, scriptReq.ScriptPath);
                                    });
                                }

                                return _scriptEngine.Execute(scriptReq.Code, scriptContext, scriptReq.Arguments, scriptReq.ScriptPath);
                            });
                        }
                        else if (!string.IsNullOrWhiteSpace(scriptReq.TransactionName))
                        {
                            string txName = HumanFriendlyNaming.ResolveTransactionName(scriptReq.TransactionName);
                            raw = scriptContext.WithTransaction(txName, () =>
                            {
                                return _scriptEngine.Execute(scriptReq.Code, scriptContext, scriptReq.Arguments, scriptReq.ScriptPath);
                            });
                        }
                        else
                        {
                            raw = _scriptEngine.Execute(scriptReq.Code, scriptContext, scriptReq.Arguments, scriptReq.ScriptPath);
                        }

                        if (raw is ExecuteScriptResult scriptResult)
                        {
                            scriptResult.ScriptPath ??= scriptReq.ScriptPath;
                            scriptContext.AttachDryRunReport(scriptResult);
                        }

                        return raw;
                    }
                    finally
                    {
                        app.Application.DocumentChanged -= onDocChanged;
                        _dialogManager.SetActiveContext(null);

                        if (changedDocs.Count > 0)
                        {
                            affectedDocuments = changedDocs;
                        }
                        else if (scriptContext.UsedDocuments.Count > 0)
                        {
                            affectedDocuments = new List<ActivityDocumentRef>(scriptContext.UsedDocuments.Count);
                            foreach (var udoc in scriptContext.UsedDocuments)
                            {
                                affectedDocuments.Add(new ActivityDocumentRef
                                {
                                    DocumentKey = string.IsNullOrEmpty(udoc.Key) ? null : udoc.Key,
                                    DocumentTitle = string.IsNullOrEmpty(udoc.Title) ? null : udoc.Title
                                });
                            }
                        }
                    }
                }, summary, agentName, cancellationToken).ConfigureAwait(false);

                var scriptResult = resultObj as ExecuteScriptResult ?? new ExecuteScriptResult
                {
                    Success = true,
                    ReturnValue = resultObj
                };

                _context.ActivityPublisher?.CompleteActivity(
                    activityId,
                    scriptResult.Success ? "Success" : "Error",
                    scriptResult.ExecutionTimeMs,
                    scriptResult.AffectedElementIds,
                    scriptResult.ErrorMessage,
                    affectedDocuments);

                AuditLogger.LogAction(agentName, summary, scriptResult.Success, scriptResult.ExecutionTimeMs, scriptResult.ErrorMessage);

                return JsonRpcResponse.Success(request.Id, scriptResult);
            }
            catch (RevitUiBusyException ex)
            {
                _context.ActivityPublisher?.CompleteActivity(activityId, "Error", 0, null, ex.Message);
                AuditLogger.LogAction(agentName, summary, false, 0, ex.Message);

                return JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.RevitUiBusy,
                    ex.Message);
            }
            catch (OperationCanceledException)
            {
                _context.ActivityPublisher?.CompleteActivity(activityId, "Error", 0, null, "Canceled");
                AuditLogger.LogAction(agentName, summary, false, 0, "Canceled");
                throw;
            }
            catch (Exception ex)
            {
                _context.ActivityPublisher?.CompleteActivity(activityId, "Error", 0, null, ex.Message);
                AuditLogger.LogAction(agentName, summary, false, 0, ex.Message);

                return JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.ScriptExecutionFailed,
                    $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        public void Dispose()
        {
            _dialogManager?.Dispose();
        }
    }
}
