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
            // from Idling (ExternalEvent cannot fire there). Modal dialogs still block everything.
            if (handler.RequiresIdleUi)
            {
                var session = _sessionInfoProvider();
                bool readOnlyEditMode = handler is IEditModeReadOnlyHandler;

                if (session.UiState == RevitUiStates.ModalActive ||
                    (session.UiState == RevitUiStates.InSketchMode && !readOnlyEditMode))
                {
                    string detail = session.UiState == RevitUiStates.InSketchMode
                        ? $"edit mode: {(string.IsNullOrWhiteSpace(session.EditMode) ? "unknown" : session.EditMode)}"
                        : "a modal dialog is open";
                    string hint = session.UiState == RevitUiStates.InSketchMode
                        ? "Finish or cancel the active edit mode in Revit to run modifying tools. Read-only tools (query_elements, inspect_element_geometry, check_intersections, inspect_schema, inspect_family, export_view_image, export_schedule, get_bim_map) still work."
                        : "Close the open dialog in Revit before executing.";

                    return JsonRpcResponse.CreateError(
                        request.Id,
                        JsonRpcErrorCodes.RevitUiBusy,
                        $"Revit UI is busy ({detail}). {hint}");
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
