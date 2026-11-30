using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class CreateAnnotationsTool : IMcpTool
    {
        public string Name => "create_annotations";
        public string Description =>
            "Create annotations in a Revit view: a dimension chain along the X or Y axis across elements and/or grids " +
            "(the common 'dimension the columns on this plan' task), independent tags for a set of elements, or a text note. " +
            "Dimensions are built from witness references picked automatically: element reference, or a planar face perpendicular " +
            "to the axis (needed for solids whose element reference is not dimensionable). Offset is measured from the extreme " +
            "bounding-box edge of the dimensioned elements towards the requested side. Works on plan, section and drafting views.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of what you are annotating, written in the user's conversation language for the Revit dockable activity pane."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Short human-readable transaction name for Revit Undo, in the user's conversation language (e.g. 'Column dimensions')."
                },
                mode = new
                {
                    type = "string",
                    description = "Annotation type: 'dimension' builds one dimension chain, 'tag' places independent tags, 'text_note' creates a text note.",
                    @enum = new[] { "dimension", "tag", "text_note" }
                },
                viewId = new
                {
                    type = "integer",
                    description = "Target view ID. Defaults to the active view. Only plan, section and drafting views are accepted."
                },
                axis = new
                {
                    type = "string",
                    description = "Dimension direction in world coordinates: 'x' (chain measures along X, placed above/below) or 'y' (chain measures along Y, placed left/right). Default 'x'.",
                    @enum = new[] { "x", "y" }
                },
                side = new
                {
                    type = "string",
                    description = "Which side of the dimensioned elements the chain is placed on: 'max' (top for axis x, right for axis y) or 'min'. Default 'max'.",
                    @enum = new[] { "min", "max" }
                },
                offsetMm = new
                {
                    type = "number",
                    description = "Distance from the extreme element edge to the dimension line, in millimeters. Default 1500. For 1:100 drawings the common chain steps are 1500, 2200, 2900 mm (15, 22, 29 mm on paper)."
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Elements to dimension or tag. For a dimension chain all witnesses (element references, faces, grids) are sorted along the axis and deduplicated within 1 mm."
                },
                includeGrids = new
                {
                    type = "boolean",
                    description = "Add every grid in the document as a witness of the dimension chain. Default false."
                },
                gridIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Specific grids to include in the dimension chain."
                },
                dimensionTypeId = new
                {
                    type = "integer",
                    description = "Optional DimensionType ID. When omitted the view default type is used."
                },
                referenceMode = new
                {
                    type = "string",
                    description = "'auto' (try the element reference, fall back to a perpendicular face), 'element' (element reference only), 'face' (one face perpendicular to the axis) or 'both_faces' (both faces of the element, giving its own width dimension). Default 'auto'.",
                    @enum = new[] { "auto", "element", "face", "both_faces" }
                },
                tagTypeId = new
                {
                    type = "integer",
                    description = "Optional tag FamilySymbol ID. When omitted a tag type of the matching tag category is picked (walls, columns, framing, floors, doors, windows, furniture, casework, generic models)."
                },
                addLeader = new
                {
                    type = "boolean",
                    description = "Whether the tag gets a leader. Default true."
                },
                position = new
                {
                    type = "object",
                    properties = new
                    {
                        x = new { type = "number" },
                        y = new { type = "number" },
                        z = new { type = "number" }
                    },
                    required = new[] { "x", "y" },
                    description = "Tag or text note position in millimeters. For tags it overrides automatic placement at the element center."
                },
                text = new
                {
                    type = "string",
                    description = "Text note content. Required for mode 'text_note'."
                },
                textNoteTypeId = new
                {
                    type = "integer",
                    description = "Optional TextNoteType ID for mode 'text_note'."
                }
            },
            required = new[] { "mode" }
        };

        public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var request = JsonSerializer.Deserialize<CreateAnnotationsRequest>(arguments?.ToJsonString() ?? "{}", context.JsonOptions)
                          ?? new CreateAnnotationsRequest();

            return ExecuteCoreAsync(context, idValue, request, cancellationToken);
        }

        private static async Task<JsonRpcResponse> ExecuteCoreAsync(McpToolContext context, object? idValue, CreateAnnotationsRequest request, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            var result = await client.CreateAnnotationsAsync(request, cancellationToken).ConfigureAwait(false);
            string json = JsonSerializer.Serialize(result, context.JsonOptions);
            return context.FormatMcpTextResult(idValue, json);
        }
    }
}
