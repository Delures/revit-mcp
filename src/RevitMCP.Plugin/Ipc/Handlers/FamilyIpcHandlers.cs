using System;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    /// <summary>
    /// Read-only family snapshot. Requires an idle UI because it touches document views and geometry.
    /// </summary>
    public class InspectFamilyIpcHandler : IIpcHandler, IEditModeReadOnlyHandler
    {
        private readonly IpcContext _context;

        public InspectFamilyIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "inspect_family";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<InspectFamilyRequest>(request, Method, out var familyReq, out var errorResponse))
            {
                return errorResponse!;
            }

            string summary = HumanFriendlyNaming.ResolveActivitySummary(familyReq.ActionSummary, null, "inspect_family");

            return await IpcRequestHelper.DispatchSimpleAsync(
                _context,
                request.Id,
                summary,
                app =>
                {
                    var doc = app.ActiveUIDocument?.Document;
                    if (doc == null)
                    {
                        throw new InvalidOperationException("No active document in Revit.");
                    }
                    return InspectFamilyHandler.Execute(app, doc, familyReq);
                },
                cancellationToken,
                readOnly: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Batch family parameter CRUD. Mutating, so it reports through the activity pane like
    /// manage_parameters; requires an idle UI because it edits the family document.
    /// </summary>
    public class FamilyParametersIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public FamilyParametersIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "family_parameters";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<FamilyParametersRequest>(request, Method, out var familyReq, out var errorResponse))
            {
                return errorResponse!;
            }

            string summary = HumanFriendlyNaming.ResolveActivitySummary(
                familyReq.ActionSummary, familyReq.Action, "family parameters", familyReq.Items?.Count ?? 0);
            string agent = HumanFriendlyNaming.ResolveAgentName(familyReq.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => FamilyParametersHandler.Execute(app, familyReq),
                familyRes => (familyRes.Success, null, familyRes.ErrorMessage),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
