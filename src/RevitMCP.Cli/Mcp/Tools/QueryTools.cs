using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class InspectSchemaTool : IMcpTool
    {
        public string Name => "inspect_schema";
        public string Description => "Inspect project categories, family types, and parameter definitions without modifying the model.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of schema inspection in user's language for the Revit activity pane (e.g. 'Inspecting wall types')."
                },
                category = new
                {
                    type = "string",
                    description = "Category name or BuiltInCategory (e.g. 'Walls', 'OST_Walls'). If omitted, lists active model categories."
                },
                family = new
                {
                    type = "string",
                    description = "Optional family name to filter types by."
                },
                includeParameters = new
                {
                    type = "boolean",
                    description = "Whether to inspect parameter definitions on types (default false)."
                },
                sections = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "categories", "project_info", "units", "coordinates", "grids_levels", "worksets", "links_imports", "shared_params", "warnings", "rooms", "all" }
                    },
                    description = "Optional list of schema sections to collect: 'categories' (default), 'project_info', 'units', 'coordinates', 'grids_levels', 'worksets', 'links_imports', 'shared_params', 'warnings', 'rooms'. Use 'all' for every section."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<InspectSchemaRequest>(json, context.JsonOptions) ?? new InspectSchemaRequest();
            var result = await client.InspectSchemaAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class QueryElementsTool : IMcpTool
    {
        public string Name => "query_elements";
        public string Description => "Query elements in active Revit document with category, level, spatial bounding box (mm), and parameter filters with pagination.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of element search in user's language for the Revit activity pane (e.g. 'Querying structural floors')."
                },
                category = new
                {
                    type = "string",
                    description = "Category name (e.g. 'Walls', 'OST_Walls')."
                },
                level = new
                {
                    type = "string",
                    description = "Level name or Level ID."
                },
                boundingBox = new
                {
                    type = "object",
                    description = "Axis-aligned bounding box in millimeters, in PROJECT (world) coordinates (origin at the project base point, same frame as create_elements/transform_elements and inspect_element_geometry): { 'min': [x, y, z], 'max': [x, y, z] }. Selects elements whose bounding box intersects this box."
                },
                parameters = new
                {
                    type = "array",
                    description = "Parameter filters: array of { 'name': '...', 'operator': 'Equals|Contains|StartsWith|GreaterThan|LessThan', 'value': '...' }."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of elements to return (default 50, max 2000 when includeParameters=false, max 500 when includeParameters=true)."
                },
                offset = new
                {
                    type = "integer",
                    description = "Offset for pagination (default 0)."
                },
                fields = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "boundingbox" }
                    },
                    description = "Optional extra fields to include. The only recognized token is 'boundingbox' (adds the element's mm bounding box in project coordinates). Identity fields (id, category, typeName, familyName, level) are always returned; parameters are controlled separately by includeParameters / parameterNames, not by this list. Omit or pass [] for the default (no bounding box)."
                },
                mode = new
                {
                    type = "string",
                    description = "'elements' (default, return element list) or 'summary' (no element list, only aggregations/grouping/parameter audit).",
                    @enum = new[] { "elements", "summary" }
                },
                groupBy = new
                {
                    type = "array",
                    items = new
                    {
                        type = "string",
                        @enum = new[] { "category", "level", "workset", "family", "type" }
                    },
                    description = "Optional grouping dimensions for exact per-group counts (without 200-element trimming): 'category', 'level', 'workset', 'family', 'type'."
                },
                includeParameters = new
                {
                    type = "boolean",
                    description = "Whether to serialize the full parameter dictionary of each element (default true). Set false to keep responses small."
                },
                parameterNames = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of parameter names to return (instead of the full dictionary)."
                },
                includeTypeParameters = new
                {
                    type = "boolean",
                    description = "Whether parameter filters and fill-rate checks also look at element type parameters (default false)."
                },
                parameterAudit = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "List of parameter names to compute fill rate for (e.g. ['ADSK_Marka', 'ADSK_Position'])."
                },
                resolveLevelFallback = new
                {
                    type = "boolean",
                    description = "Whether to resolve element level via fallback built-in parameters when LevelId is invalid (default true)."
                },
                checkLevelQuality = new
                {
                    type = "boolean",
                    description = "Whether to report elements missing a level and multi-level walls/columns (default false)."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<QueryElementsRequest>(json, context.JsonOptions) ?? new QueryElementsRequest();
            var result = await client.QueryElementsAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }
}
