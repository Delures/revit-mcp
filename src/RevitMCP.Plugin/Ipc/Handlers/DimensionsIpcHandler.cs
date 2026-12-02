using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands.Dimensions;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    public class ManageDimensionsIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ManageDimensionsIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "manage_dimensions";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ManageDimensionsRequest>(request, Method, out var dimReq, out var errorResponse))
            {
                return errorResponse!;
            }

            int itemCount = dimReq.Items?.Count ?? dimReq.AdjustItems?.Count ?? dimReq.Witnesses?.Count ?? dimReq.Adjustments?.Count ?? 0;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(dimReq.ActionSummary, dimReq.Action, "dimensions", itemCount);
            string agent = HumanFriendlyNaming.ResolveAgentName(dimReq.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app =>
                {
                    var handler = new ManageDimensionsHandler();
                    return handler.Execute(app, dimReq);
                },
                res =>
                {
                    List<long>? affected = null;
                    if (res.DimensionId.HasValue)
                    {
                        affected = new List<long> { res.DimensionId.Value };
                    }
                    else if (res.BatchResults != null)
                    {
                        affected = new List<long>();
                        foreach (var item in res.BatchResults)
                        {
                            if (item.Success && item.DimensionId.HasValue)
                            {
                                affected.Add(item.DimensionId.Value);
                            }
                        }
                        if (affected.Count == 0) affected = null;
                    }
                    return (res.Success, affected, res.ErrorMessage);
                },
                cancellationToken).ConfigureAwait(false);
        }
    }
}
