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
    public class CreateAnnotationsIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public CreateAnnotationsIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "create_annotations";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<CreateAnnotationsRequest>(request, Method, out var annotationReq, out var errorResponse))
            {
                return errorResponse!;
            }

            string summary = HumanFriendlyNaming.ResolveActivitySummary(annotationReq.ActionSummary, annotationReq.Mode, "annotate");
            string agent = HumanFriendlyNaming.ResolveAgentName(annotationReq.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app =>
                {
                    var handler = new CreateAnnotationsHandler();
                    return handler.Execute(app, annotationReq);
                },
                aRes => (aRes.Success, aRes.CreatedElementIds, aRes.ErrorMessage),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
