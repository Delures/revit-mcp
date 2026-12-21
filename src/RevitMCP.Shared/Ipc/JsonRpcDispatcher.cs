using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;

namespace RevitMCP.Shared.Ipc
{
    /// <summary>
    /// Router and middleware pipeline for incoming JSON-RPC requests.
    /// </summary>
    public class JsonRpcDispatcher : IDisposable
    {
        private readonly Dictionary<string, IIpcHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Func<RevitSessionInfo> _sessionInfoProvider;

        public JsonRpcDispatcher(Func<RevitSessionInfo> sessionInfoProvider)
        {
            _sessionInfoProvider = sessionInfoProvider ?? throw new ArgumentNullException(nameof(sessionInfoProvider));
        }

        public void Register(IIpcHandler handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            _handlers[handler.Method] = handler;
        }

        public bool TryGetHandler(string method, out IIpcHandler? handler)
        {
            return _handlers.TryGetValue(method, out handler);
        }

        public async Task<JsonRpcResponse> DispatchAsync(JsonRpcRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Method))
            {
                return JsonRpcResponse.CreateError(request?.Id, JsonRpcErrorCodes.InvalidRequest, "Method cannot be empty.");
            }

            if (!_handlers.TryGetValue(request.Method, out var handler))
            {
                return JsonRpcResponse.CreateError(
                    request.Id,
                    JsonRpcErrorCodes.MethodNotFound,
                    $"Unknown method '{request.Method}'");
            }

            // Middleware: Revit UI Busy Check.
            // Read-only handlers are allowed through in an edit mode because they are serviced
            // from Idling (ExternalEvent cannot fire there). Modal dialogs, Starting, and Busy
            // document operations block everything that requires an idle Revit UI.
            if (handler.RequiresIdleUi)
            {
                var session = _sessionInfoProvider();
                bool readOnlyEditMode = handler is IEditModeReadOnlyHandler;

                bool blocked =
                    session.UiState == RevitUiStates.Starting ||
                    session.UiState == RevitUiStates.Busy ||
                    session.UiState == RevitUiStates.ModalActive ||
                    (session.UiState == RevitUiStates.InSketchMode && !readOnlyEditMode);

                if (blocked)
                {
                    string reasonSuffix = string.IsNullOrWhiteSpace(session.BusyReason)
                        ? string.Empty
                        : $" ({session.BusyReason})";

                    string detail;
                    string hint;

                    switch (session.UiState)
                    {
                        case RevitUiStates.Starting:
                            detail = $"Revit is starting up{reasonSuffix}";
                            hint = "Wait until Revit finishes loading and reaches idle state before calling model tools.";
                            break;

                        case RevitUiStates.Busy:
                            detail = string.IsNullOrWhiteSpace(session.BusyReason)
                                ? "Revit is busy with an ongoing operation"
                                : session.BusyReason!;
                            hint = "On large models, opening/creating/saving/syncing/upgrading or heavy scripts can normally take up to ~10 minutes with no Idling ticks. Do not assume Revit has hung or try to kill/restart it; wait and poll ping or list_revit_instances, then retry once uiState is Ready.";
                            break;

                        case RevitUiStates.InSketchMode:
                            detail = $"edit mode: {(string.IsNullOrWhiteSpace(session.EditMode) ? "unknown" : session.EditMode)}";
                            hint = "Finish or cancel the active edit mode in Revit to run modifying tools. Read-only tools (query_elements, inspect_element_geometry, check_intersections, inspect_schema, inspect_family, export_view_image, export_schedule) still work.";
                            break;

                        default: // ModalActive
                            detail = string.IsNullOrWhiteSpace(session.BusyReason)
                                ? "a modal dialog is open"
                                : session.BusyReason!;
                            hint = "Call manage_dialogs with action='inspect' to inspect the open dialog's title, message, and buttons, then dismiss safe informational dialogs with action='click' (ask the user first if a button is flagged isDangerous=true).";
                            break;
                    }

                    string idlingInfo = session.LastIdlingUtc.HasValue
                        ? $" Last idle {Math.Max(0.0, (DateTime.UtcNow - session.LastIdlingUtc.Value).TotalSeconds):F1}s ago."
                        : " Revit has not reached idle state yet.";

                    return JsonRpcResponse.CreateError(
                        request.Id,
                        JsonRpcErrorCodes.RevitUiBusy,
                        $"Revit UI is busy ({detail}). {hint}{idlingInfo}");
                }
            }

            try
            {
                return await handler.HandleAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return JsonRpcResponse.CreateError(request.Id, JsonRpcErrorCodes.InternalError, ex.Message);
            }
        }

        public void Dispose()
        {
            foreach (var handler in _handlers.Values)
            {
                if (handler is IDisposable disposable)
                {
                    try { disposable.Dispose(); } catch { }
                }
            }
            _handlers.Clear();
        }
    }
}
