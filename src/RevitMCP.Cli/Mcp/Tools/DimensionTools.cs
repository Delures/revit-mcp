using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ManageDimensionsTool : IMcpTool
    {
        public string Name => "manage_dimensions";

        public string Description =>
            "Inspect, create, batch-create, and adjust dimensions in a Revit view (plans, sections, elevations, drafting views). " +
            "ALWAYS prefer this tool (especially 'create_linear_batch' and 'adjust_text_batch') over 'execute_csharp' for dimensioning — " +
            "it automatically handles Revit 2023 linked-element references (:0:RVTLINK), DetailLevel.Fine face extraction, " +
            "deterministic autoStagger of tight labels, inter-dimension text overlap detection, and single-transaction Undo. " +
            "Actions: 'inspect' (view UV frame, category visibility, view template & plan view range, DimensionTypes with project usage counts, " +
            "visible datums [grids/levels/reference planes], links, existing dimensions & text overlaps), " +
            "'create_linear' (single dimension or chain from grids, levels, reference_planes, faces, view-perpendicular edges, or family_refs across host or linked models; automatically resolves CurtainWall mullions/panels for face/edge; supports 'horizontal', 'vertical', or 'aligned' direction), " +
            "'create_linear_batch' (create many linear dimensions/chains in ONE Undo transaction with autoStagger & overlap report), " +
            "'create_spot_elevation' (spot elevation snapped onto a planar face), " +
            "'adjust_text' (move/reset text position or set prefix/suffix/above/below on a single dimension), and " +
            "'adjust_text_batch' (stagger or adjust many existing dimensions in ONE Undo transaction with overlap report). " +
            "Recommended workflow: 1) call 'inspect' once for view frame, datums, and active styles; " +
            "2) collect target element IDs/bboxes in one pass; " +
            "3) keep plans rule-based (layout offsets & grouping rules rather than hand-listing coordinates for every element) " +
            "and batch-create with 'create_linear_batch'; " +
            "4) resolve any reported 'textOverlaps' in one 'adjust_text_batch' call and verify with 'export_view_image'. " +
            "All coordinates and offsets are in millimeters.";

        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                action = new
                {
                    type = "string",
                    description = "Operation to perform: 'inspect', 'create_linear', 'create_linear_batch', 'create_spot_elevation', 'adjust_text', or 'adjust_text_batch'.",
                    @enum = new[] { "inspect", "create_linear", "create_linear_batch", "create_spot_elevation", "adjust_text", "adjust_text_batch" }
                },
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary in the user's conversation language for the Revit dockable activity pane."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Short human-readable transaction name for Revit Undo, in the user's conversation language."
                },
                viewId = new
                {
                    type = "integer",
                    description = "Target view ID. Defaults to the active view (or dimension owner view for adjust_text / adjust_text_batch)."
                },
                includeExistingDimensions = new
                {
                    type = "boolean",
                    description = "For 'inspect': whether to include existing dimensions on the view (default true)."
                },
                includeDimensionTypes = new
                {
                    type = "boolean",
                    description = "For 'inspect': whether to include available Linear and SpotElevation types (default true)."
                },
                includeUnusedDimensionTypes = new
                {
                    type = "boolean",
                    description = "For 'inspect': include unused DimensionTypes (usedInProjectCount == 0). Default false (returns all used styles, or up to 5 fallback styles per group if none are used yet)."
                },
                maxExistingDimensions = new
                {
                    type = "integer",
                    description = "For 'inspect': max existing dimensions to return (default 100)."
                },
                includeDatums = new
                {
                    type = "boolean",
                    description = "For 'inspect': whether to include visible grids, levels (sections/elevations), and reference planes with view UV coordinates (default true)."
                },
                includeLinks = new
                {
                    type = "boolean",
                    description = "For 'inspect': whether to include RevitLinkInstance visibility and origins (default true)."
                },
                dimensionTypeId = new
                {
                    type = "integer",
                    description = "Optional DimensionType ID for 'create_linear', 'create_linear_batch', or 'create_spot_elevation'."
                },
                dimensionTypeName = new
                {
                    type = "string",
                    description = "Optional DimensionType name (exact or partial match) when dimensionTypeId is not set."
                },
                direction = new
                {
                    type = "string",
                    description = "For 'create_linear': measurement direction in view UV coordinates: 'horizontal' (RightDirection), 'vertical' (UpDirection), or 'aligned' (arbitrary angle in view plane; requires lineStartUvMm+lineEndUvMm or lineStartMm+lineEndMm). Default 'horizontal'.",
                    @enum = new[] { "horizontal", "vertical", "aligned" }
                },
                lineOffsetMm = new
                {
                    type = "number",
                    description = "For 'create_linear': coordinate of the dimension line along the perpendicular view axis (V for horizontal, U for vertical) in mm from view.Origin."
                },
                lineStartUvMm = new
                {
                    type = "object",
                    properties = new { u = new { type = "number" }, v = new { type = "number" } },
                    required = new[] { "u", "v" },
                    description = "Optional explicit start point of the dimension line in view UV mm (requires lineEndUvMm)."
                },
                lineEndUvMm = new
                {
                    type = "object",
                    properties = new { u = new { type = "number" }, v = new { type = "number" } },
                    required = new[] { "u", "v" },
                    description = "Optional explicit end point of the dimension line in view UV mm (requires lineStartUvMm)."
                },
                lineStartMm = new
                {
                    type = "object",
                    properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } },
                    required = new[] { "x", "y" },
                    description = "Optional explicit world start point in mm (projected onto view plane; requires lineEndMm)."
                },
                lineEndMm = new
                {
                    type = "object",
                    properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } },
                    required = new[] { "x", "y" },
                    description = "Optional explicit world end point in mm (projected onto view plane; requires lineStartMm)."
                },
                witnesses = new
                {
                    type = "array",
                    description = "For 'create_linear': ordered witness references (at least 2 resolved planes required; face side:'both' expands into 2).",
                    items = BuildWitnessItemSchema()
                },
                sortWitnesses = new { type = "boolean", description = "For 'create_linear' / 'create_linear_batch': sort witnesses along measurement axis (default true)." },
                deduplicateToleranceMm = new { type = "number", description = "For 'create_linear' / 'create_linear_batch': merge coincident planes within this tolerance in mm (default 0.5)." },
                prefix = new { type = "string", description = "Optional text prefix applied to all segments." },
                suffix = new { type = "string", description = "Optional text suffix applied to all segments." },
                above = new { type = "string", description = "Optional text above the dimension line." },
                below = new { type = "string", description = "Optional text below the dimension line." },
                autoStagger = new { type = "boolean", description = "Automatically separate tight/overlapping segment labels within a linear dimension (inline along the dimension line first, then diagonal-safe off-line leaders that never cross digits). Default: true for 'create_linear' / 'create_linear_batch', false for 'adjust_text' / 'adjust_text_batch'." },
                textAdjustments = new
                {
                    type = "array",
                    description = "Optional per-segment text position/label adjustments applied right after creating a linear dimension.",
                    items = BuildAdjustmentItemSchema()
                },
                items = new
                {
                    type = "array",
                    description = "For 'create_linear_batch': list of linear dimensions/chains to create in ONE Undo transaction.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            label = new { type = "string", description = "Optional human-readable label echoed in batchResults." },
                            direction = new
                            {
                                type = "string",
                                description = "'horizontal' (RightDirection), 'vertical' (UpDirection), or 'aligned' (arbitrary angle in view plane; requires lineStartUvMm+lineEndUvMm or lineStartMm+lineEndMm). Default 'horizontal'.",
                                @enum = new[] { "horizontal", "vertical", "aligned" }
                            },
                            lineOffsetMm = new { type = "number", description = "Coordinate of dimension line along perpendicular view axis in mm from view.Origin." },
                            lineStartUvMm = new { type = "object", properties = new { u = new { type = "number" }, v = new { type = "number" } }, required = new[] { "u", "v" } },
                            lineEndUvMm = new { type = "object", properties = new { u = new { type = "number" }, v = new { type = "number" } }, required = new[] { "u", "v" } },
                            lineStartMm = new { type = "object", properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } }, required = new[] { "x", "y" } },
                            lineEndMm = new { type = "object", properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } }, required = new[] { "x", "y" } },
                            witnesses = new { type = "array", items = BuildWitnessItemSchema() },
                            sortWitnesses = new { type = "boolean" },
                            deduplicateToleranceMm = new { type = "number" },
                            dimensionTypeId = new { type = "integer" },
                            dimensionTypeName = new { type = "string" },
                            prefix = new { type = "string" },
                            suffix = new { type = "string" },
                            above = new { type = "string" },
                            below = new { type = "string" },
                            autoStagger = new { type = "boolean", description = "Per-item autoStagger override (inherits top-level autoStagger, default true)." },
                            textAdjustments = new { type = "array", items = BuildAdjustmentItemSchema() }
                        },
                        required = new[] { "witnesses" }
                    }
                },
                adjustItems = new
                {
                    type = "array",
                    description = "For 'adjust_text_batch': list of existing dimensions to stagger/adjust in ONE Undo transaction.",
                    items = new
                    {
                        type = "object",
                        properties = new
                        {
                            label = new { type = "string", description = "Optional human-readable label echoed in batchResults." },
                            dimensionId = new { type = "integer", description = "Existing Dimension element ID." },
                            autoStagger = new { type = "boolean", description = "Per-item autoStagger override (inherits top-level autoStagger, default false)." },
                            adjustments = new { type = "array", items = BuildAdjustmentItemSchema() }
                        },
                        required = new[] { "dimensionId" }
                    }
                },
                continueOnError = new
                {
                    type = "boolean",
                    description = "For batch actions: if true (default), record per-item error and continue remaining items; if false, roll back the entire transaction on first error."
                },
                detectOverlaps = new
                {
                    type = "boolean",
                    description = "For 'inspect', 'create_linear_batch', and 'adjust_text_batch': scan view for overlapping 2D dimension text boxes and return textOverlaps (default true)."
                },
                maxOverlaps = new
                {
                    type = "integer",
                    description = "Max overlapping text pairs to return in textOverlaps (default 50; totalOverlapCount still reports full count)."
                },
                elementId = new { type = "integer", description = "For 'create_spot_elevation': target element ID." },
                linkInstanceId = new { type = "integer", description = "For 'create_spot_elevation': optional RevitLinkInstance ID." },
                side = new
                {
                    type = "string",
                    description = "For 'create_spot_elevation': 'top' or 'bottom' face (default 'top').",
                    @enum = new[] { "top", "bottom" }
                },
                nearPointMm = new
                {
                    type = "object",
                    properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } },
                    description = "For 'create_spot_elevation': optional world point to pick nearest target face."
                },
                originUvMm = new
                {
                    type = "object",
                    properties = new { u = new { type = "number" }, v = new { type = "number" } },
                    required = new[] { "u", "v" },
                    description = "For 'create_spot_elevation': desired point in view UV mm (snapped onto face polygon)."
                },
                originMm = new
                {
                    type = "object",
                    properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } },
                    description = "For 'create_spot_elevation': desired world point in mm (snapped onto face polygon)."
                },
                hasLeader = new { type = "boolean", description = "For 'create_spot_elevation': draw leader (default true)." },
                bendOffsetUvMm = new
                {
                    type = "object",
                    properties = new { du = new { type = "number" }, dv = new { type = "number" } },
                    description = "For 'create_spot_elevation': bend offset in view UV mm from origin (scale-adaptive defaults: section 9*scale mm horizontal, plan 6*scale mm diagonal)."
                },
                endOffsetUvMm = new
                {
                    type = "object",
                    properties = new { du = new { type = "number" }, dv = new { type = "number" } },
                    description = "For 'create_spot_elevation': shoulder end offset in view UV mm from origin (scale-adaptive defaults: section 21*scale mm, plan 18*scale mm)."
                },
                dimensionId = new { type = "integer", description = "For 'adjust_text': existing Dimension element ID." },
                adjustments = new
                {
                    type = "array",
                    description = "For 'adjust_text': list of text adjustments by segmentIndex.",
                    items = BuildAdjustmentItemSchema()
                }
            },
            required = new[] { "action" }
        };

        private static object BuildWitnessItemSchema() => new
        {
            type = "object",
            properties = new
            {
                source = new
                {
                    type = "string",
                    description = "Witness reference source: 'grid', 'level', 'reference_plane', 'face' (auto-inspects mullions/panels on CurtainWalls), 'edge' (view-perpendicular linear edges such as vertical wall corners on plans — ideal for angled facades and miter-joined walls without helper ReferencePlanes), or 'family_ref'.",
                    @enum = new[] { "grid", "level", "reference_plane", "face", "edge", "family_ref" }
                },
                elementId = new { type = "integer", description = "Element ID in host document (or linked document when linkInstanceId is set)." },
                linkInstanceId = new { type = "integer", description = "Optional RevitLinkInstance ID when element lives in a linked model." },
                side = new
                {
                    type = "string",
                    description = "For source='face' or 'edge': 'min', 'max', or 'both' (picks extreme faces/edges along measurement axis).",
                    @enum = new[] { "min", "max", "both" }
                },
                nearUvMm = new { type = "number", description = "For source='face' or 'edge': axis position in view UV mm to pick the nearest face/edge." },
                nearPointMm = new
                {
                    type = "object",
                    properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } },
                    description = "For source='face' or 'edge': world point in mm to pick the nearest face/edge."
                },
                faceIndex = new { type = "integer", description = "For source='face': exact face index." },
                familyRefType = new
                {
                    type = "string",
                    description = "For source='family_ref': Left, Right, Front, Back, CenterLeftRight, CenterFrontBack, Top, Bottom, CenterElevation."
                },
                toleranceMm = new { type = "number", description = "Matching tolerance in mm for nearUvMm/nearPointMm (default 60)." },
                label = new { type = "string", description = "Optional label echoed in resolvedWitnesses." }
            },
            required = new[] { "source", "elementId" }
        };

        private static object BuildAdjustmentItemSchema() => new
        {
            type = "object",
            properties = new
            {
                segmentIndex = new { type = "integer", description = "Zero-based segment index (default 0)." },
                offsetUvMm = new
                {
                    type = "object",
                    properties = new { du = new { type = "number" }, dv = new { type = "number" } },
                    required = new[] { "du", "dv" },
                    description = "Relative shift in view UV mm."
                },
                fromOrigin = new { type = "boolean", description = "If true, resets text to its default resting position on the dimension line (preserving Revit's text-to-line offset) before applying offsetUvMm." },
                positionUvMm = new
                {
                    type = "object",
                    properties = new { u = new { type = "number" }, v = new { type = "number" } },
                    required = new[] { "u", "v" },
                    description = "Absolute text position in view UV coordinates (mm): U = view right, V = view up, origin = view origin (same frame as ViewFrameInfo / export_view_image cropUvMm). Used when positionMm is absent; takes precedence over offsetUvMm."
                },
                positionMm = new
                {
                    type = "object",
                    properties = new { x = new { type = "number" }, y = new { type = "number" }, z = new { type = "number" } },
                    description = "Absolute text position in PROJECT (world) coordinates (mm), projected onto the view plane. Highest-precedence position option (overrides positionUvMm and offsetUvMm)."
                },
                reset = new { type = "boolean", description = "If true, resets the text to its default resting position on the dimension line (Revit ResetTextPosition), ignoring offsetUvMm / positionUvMm / positionMm." },
                prefix = new { type = "string" },
                suffix = new { type = "string" },
                above = new { type = "string" },
                below = new { type = "string" }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageDimensionsRequest>(json, context.JsonOptions) ?? new ManageDimensionsRequest();
            var result = await client.ManageDimensionsAsync(req, cancellationToken).ConfigureAwait(false);
            string serialized = JsonSerializer.Serialize(result, context.JsonOptions);
            return context.FormatMcpTextResult(idValue, serialized, isError: !result.Success);
        }
    }
}
