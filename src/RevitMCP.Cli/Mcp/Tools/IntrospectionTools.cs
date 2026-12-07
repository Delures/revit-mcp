using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Introspection;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class RevitApiLookupTool : IMcpTool
    {
        public string Name => "revit_api_lookup";

        public string Description =>
            "Read-only reflection over the Revit API assemblies loaded in the running Revit version. " +
            "Returns real signatures, overloads, [Obsolete] flags, enum values and XML documentation, including " +
            "documented exceptions. Use it before writing C# for any type or member you are not certain about " +
            "(for example 'Wall.Create', 'FilteredElementCollector', 'Dimension.Curve'). " +
            "No open document is required and nothing is executed.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                query = new
                {
                    type = "string",
                    description = "API name or keywords: 'Wall.Create', 'Autodesk.Revit.DB.ElementId', 'create floor from boundary'."
                },
                kind = new
                {
                    type = "string",
                    description = "Filter: 'any' (default), 'type', 'enum', 'member', 'method', 'property', 'field', 'event', 'constructor'.",
                    @enum = new[] { "any", "type", "enum", "member", "method", "property", "field", "event", "constructor" }
                },
                includeInherited = new
                {
                    type = "boolean",
                    description = "Include inherited members when listing a type (default false)."
                },
                includeObsolete = new
                {
                    type = "boolean",
                    description = "Include [Obsolete] entries (default true). Set false to see only the current API."
                },
                includeDocs = new
                {
                    type = "boolean",
                    description = "Include XML summaries, parameter docs and documented exceptions (default true)."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of matches (1-100, default 10)."
                },
                offset = new
                {
                    type = "integer",
                    description = "Skip the first N matches; use with limit to page through long member lists."
                }
            },
            required = new[] { "query" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            string json = arguments?.ToJsonString() ?? "{}";
            var request = JsonSerializer.Deserialize<ApiLookupRequest>(json, context.JsonOptions) ?? new ApiLookupRequest();

            if (string.IsNullOrWhiteSpace(request.Query))
            {
                return context.FormatMcpErrorResult(idValue, "'query' is required for revit_api_lookup.");
            }

            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            var result = await client.RevitApiLookupAsync(request, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }
}
