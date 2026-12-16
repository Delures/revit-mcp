using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class ExportViewImageTool : IMcpTool
    {
        public string Name => "export_view_image";
        public string Description => "Export an image (PNG or JPEG) of the active Revit view or a specified view, optionally cropped to a region for zoomed-in inspection. Returns Base64-encoded image data in standard MCP image format for multimodal LLM vision analysis. Crop by explicit window (cropUvMm, view UV coordinates in mm — same frame as manage_dimensions ViewFrameInfo) or by elements (cropElementIds + cropMarginMm). The result echoes the applied cropUvMm so you can zoom further into sub-regions. The model is not modified (temporary view is rolled back). Cropping is not supported on sheets or perspective 3D views. Image size is controlled solely by pixelSize (longest dimension, FitToPage); there is no separate DPI control.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary in the user's conversation language for the Revit dockable activity pane (e.g. 'Exporting 3D view snapshot')."
                },
                viewId = new
                {
                    type = "integer",
                    description = "Optional View ID. If omitted or null, exports the current active view. viewName is used when viewId is absent."
                },
                viewName = new
                {
                    type = "string",
                    description = "Optional view name (case-insensitive, non-template views). Used when viewId is absent."
                },
                format = new
                {
                    type = "string",
                    description = "Image format: 'png' or 'jpeg'. Default 'png'.",
                    @enum = new[] { "png", "jpeg" }
                },
                pixelSize = new
                {
                    type = "integer",
                    description = "Longest image dimension in pixels (e.g. 1024, 2048); the view is fitted to this size (FitToPage), preserving aspect ratio. Default 1024. This is the only size control — there is no DPI parameter."
                },
                returnBase64 = new
                {
                    type = "boolean",
                    description = "Whether to return the Base64 image payload in MCP image content. Default true."
                },
                saveToDisk = new
                {
                    type = "boolean",
                    description = "Whether to save the image to disk (default %TEMP%\\RevitMCP_Images\\<viewId>_<viewName>.<ext> when outputPath is omitted). Default false."
                },
                outputPath = new
                {
                    type = "string",
                    description = "Optional custom destination file path. Providing outputPath saves the image to disk at that path."
                },
                cropUvMm = new
                {
                    type = "object",
                    description = "Optional crop window in view UV coordinates (mm): U = view right, V = view up, origin = view origin. Same frame as manage_dimensions ViewFrameInfo. Mutually exclusive with cropElementIds. Not supported on sheets or perspective 3D views.",
                    properties = new
                    {
                        minU = new { type = "number" },
                        minV = new { type = "number" },
                        maxU = new { type = "number" },
                        maxV = new { type = "number" }
                    },
                    required = new[] { "minU", "minV", "maxU", "maxV" }
                },
                cropElementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Optional element IDs to frame: the crop window is the union of their bounding boxes projected into the view, expanded by cropMarginMm. Mutually exclusive with cropUvMm."
                },
                cropMarginMm = new
                {
                    type = "number",
                    description = "Margin (mm) added on every side of the cropElementIds window. Default 500."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ExportViewImageRequest>(json, context.JsonOptions) ?? new ExportViewImageRequest();
            var result = await client.ExportViewImageAsync(req, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                return context.FormatMcpErrorResult(idValue, result.ErrorMessage ?? "Failed to export view image.");
            }

            if (!string.IsNullOrEmpty(result.Base64Data))
            {
                return JsonRpcResponse.Success(idValue, new
                {
                    content = new object[]
                    {
                        new
                        {
                            type = "image",
                            data = result.Base64Data,
                            mimeType = result.MimeType
                        },
                        new
                        {
                            type = "text",
                            text = JsonSerializer.Serialize(new
                            {
                                success = true,
                                viewId = result.ViewId,
                                viewName = result.ViewName,
                                format = result.Format,
                                width = result.Width,
                                height = result.Height,
                                fileSizeBytes = result.FileSizeBytes,
                                savedPath = result.SavedPath,
                                cropped = result.Cropped,
                                cropUvMm = result.CropUvMm
                            }, context.JsonOptions)
                        }
                    },
                    isError = false
                });
            }

            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class ExportViewDxfTool : IMcpTool
    {
        public string Name => "export_view_dxf";
        public string Description => "Export a Revit view (or sheet) to an ASCII DXF file in millimeters for lossless 2D analysis: every line, arc, text, dimension and hatch keeps exact coordinates and layers, so scripts (e.g. ezdxf) can detect annotation overlaps, measure distances or extract geometry without pixel-resolution limits. Returns the saved file path and size, NOT the file content — read the DXF yourself. COORDINATE FRAME: DXF X/Y are the project's world coordinates (mm, origin at the internal origin point) projected onto the view plane — NOT the view's local UV frame. The result reports dxfOriginUvMm; convert a DXF point to the view UV frame (manage_dimensions / cropUvMm) via U = X + dxfOriginUvMm.u, V = Y + dxfOriginUvMm.v. The frame is fixed and independent of the crop. Export the whole view once and filter entities by window locally instead of re-exporting. Optional crop window: cropUvMm (view UV mm — same frame as manage_dimensions ViewFrameInfo) or cropElementIds + cropMarginMm; crop only CULLS elements fully outside the window (intersecting geometry is exported untrimmed) and is not supported on sheets or perspective 3D views. The model is not modified (temporary view is rolled back). ELEMENT MAP: the result also reports elementMapPath — a sidecar JSON (<dxfName>.elements.json next to the DXF) mapping every DXF entity (by handle) to its Revit elementId, typeId and categoryId, plus entityCount/elementCount. Read it to correlate DXF geometry with Revit elements and pass elementId to other tools (query_elements, manage_parameters, inspect_element_geometry, ...); no raw-DXF XDATA parsing needed. The ids come from Revit's native XDATA (app id 'REVIT') already embedded in the .dxf.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary in the user's conversation language for the Revit dockable activity pane (e.g. 'Exporting plan view to DXF')."
                },
                viewId = new
                {
                    type = "integer",
                    description = "Optional View ID. If omitted or null, exports the current active view. viewName is used when viewId is absent."
                },
                viewName = new
                {
                    type = "string",
                    description = "Optional view name (case-insensitive, non-template views). Used when viewId is absent."
                },
                outputPath = new
                {
                    type = "string",
                    description = "Optional destination .dxf file path. Default: %TEMP%\\RevitMCP_Dxf\\<viewId>_<viewName>.dxf (overwritten on each export)."
                },
                cropUvMm = new
                {
                    type = "object",
                    description = "Optional crop window in view UV coordinates (mm): U = view right, V = view up, origin = view origin. Same frame as manage_dimensions ViewFrameInfo. Mutually exclusive with cropElementIds. Not supported on sheets or perspective 3D views.",
                    properties = new
                    {
                        minU = new { type = "number" },
                        minV = new { type = "number" },
                        maxU = new { type = "number" },
                        maxV = new { type = "number" }
                    },
                    required = new[] { "minU", "minV", "maxU", "maxV" }
                },
                cropElementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Optional element IDs to frame: the crop window is the union of their bounding boxes projected into the view, expanded by cropMarginMm. Mutually exclusive with cropUvMm."
                },
                cropMarginMm = new
                {
                    type = "number",
                    description = "Margin (mm) added on every side of the cropElementIds window. Default 500."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ExportViewDxfRequest>(json, context.JsonOptions) ?? new ExportViewDxfRequest();
            var result = await client.ExportViewDxfAsync(req, cancellationToken).ConfigureAwait(false);

            if (!result.Success)
            {
                return context.FormatMcpErrorResult(idValue, result.ErrorMessage ?? "Failed to export view DXF.");
            }

            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class CheckIntersectionsTool : IMcpTool
    {
        public string Name => "check_intersections";
        public string Description => "Check 3D geometric solid intersections and clashes between elements in Revit using native geometric engine (ElementIntersectsElementFilter, ElementIntersectsSolidFilter, BooleanOperationsUtils).";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of clash check in user's conversation language for the Revit activity pane (e.g. 'Checking slab clashes with columns')."
                },
                targetElementId = new
                {
                    type = "integer",
                    description = "Target element ID to check intersections against (e.g. floor/slab, wall, duct). Required for mode 'element'; ignored for 'matrix'/'duplicates'."
                },
                mode = new
                {
                    type = "string",
                    description = "'element' (default, single target vs candidates), 'matrix' (sourceCategories vs targetCategories), 'duplicates' (duplicate elements within sourceCategories).",
                    @enum = new[] { "element", "matrix", "duplicates" }
                },
                sourceCategories = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "For 'matrix'/'duplicates': source category names (BuiltInCategory e.g. 'OST_Walls' or Russian names)."
                },
                targetCategories = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "For 'matrix': target category names. Defaults to sourceCategories."
                },
                sourceElementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "For 'matrix'/'duplicates': explicit source element IDs to test."
                },
                levelName = new
                {
                    type = "string",
                    description = "For 'matrix'/'duplicates': optional level name to restrict source elements to."
                },
                candidateCategories = new
                {
                    type = "array",
                    items = new { type = "string" },
                    description = "Optional list of category names as displayed in the Revit UI in the current language (e.g. 'Columns', 'Walls', 'Ducts') or BuiltInCategory names (e.g. 'OST_StructuralColumns', 'OST_Walls', 'OST_DuctCurves')."
                },
                candidateElementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Optional explicit list of candidate element IDs to test against."
                },
                activeViewOnly = new
                {
                    type = "boolean",
                    description = "Whether to restrict search to elements on the active view only. Default false (entire model)."
                },
                calculateClashVolume = new
                {
                    type = "boolean",
                    description = "Whether to calculate exact 3D solid clash volume in cubic meters (m³) using BooleanOperationsUtils. Default false."
                },
                limit = new
                {
                    type = "integer",
                    description = "Maximum number of intersecting elements to return (default 100, max 1000)."
                },
                toleranceMm = new
                {
                    type = "number",
                    description = "For 'duplicates': AABB tolerance in mm for considering two elements duplicates (default 3.0 mm)."
                },
                minClashVolumeM3 = new
                {
                    type = "number",
                    description = "For 'matrix': minimum clash volume in m3 to report (default 0.0001)."
                },
                maxDurationMs = new
                {
                    type = "integer",
                    description = "For 'matrix': time budget in milliseconds before truncating (default 25000)."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<CheckIntersectionsRequest>(json, context.JsonOptions) ?? new CheckIntersectionsRequest();
            var result = await client.CheckIntersectionsAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class ManageSelectionTool : IMcpTool
    {
        public string Name => "manage_selection";
        public string Description => "Get or set the element selection in the Revit UI of the ACTIVE view/document (Revit selection is view-specific; there is no viewId parameter). 'get' reads what the user currently has selected; 'set' highlights a list of element IDs for the user. To target a different view, activate it first via manage_documents.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of selection in user's language for the Revit activity pane (e.g. 'Selecting slab in active view')."
                },
                action = new
                {
                    type = "string",
                    description = "'get' to read currently selected elements in Revit UI, 'set' to highlight a list of element IDs (default 'get').",
                    @enum = new[] { "get", "set" }
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Array of element IDs to select (for 'set')."
                }
            }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<ManageSelectionRequest>(json, context.JsonOptions) ?? new ManageSelectionRequest();
            var result = await client.ManageSelectionAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class InspectElementGeometryTool : IMcpTool
    {
        public string Name => "inspect_element_geometry";
        public string Description => "Extract precise analytical geometry of an element in millimeters (mm), in PROJECT (world) coordinates (same frame as query_elements boundingBox and create_elements/transform_elements). Always returns the element bounding box; for slabs/floors: boundary polygon points, internal holes, thickness, Z elevations; for walls/beams: location curve start/end, length, orientation; for columns (point-based family instances): insertion point; for solids: volume m3, centroid, and (with includeFaces) planar face loops. Element types without analytical curves (e.g. annotations, generic models without solids) return only the bounding box and any solid geometry.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of geometry inspection in user's language for the Revit activity pane (e.g. 'Inspecting slab geometry ID 2969454')."
                },
                elementId = new
                {
                    type = "integer",
                    description = "Revit element ID to inspect."
                },
                includeFaces = new
                {
                    type = "boolean",
                    description = "Whether to extract detailed planar face loops and normals. Default false."
                }
            },
            required = new[] { "elementId" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<InspectElementGeometryRequest>(json, context.JsonOptions) ?? new InspectElementGeometryRequest();
            var result = await client.InspectElementGeometryAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }

    public class VisualOverrideTool : IMcpTool
    {
        public string Name => "visual_override";
        public string Description => "Control view graphics, element visibility, colors, transparency, and rebar 3D solid mode. Defaults to the active view (pass viewId to target another). Actions: 'override_graphics' (color, transparency 0..100, halftone), 'reset_graphics', 'isolate' (temporary isolate), 'hide', 'unhide', 'reset_isolate' (alias 'reset_temporary_isolate' — clears the whole view's temporary hide/isolate mode, ignores elementIds), 'set_rebar_presentation' (solidIn3D, unobscuredInView). elementIds is required for every action except reset_isolate/reset_temporary_isolate.";
        public object InputSchema => new
        {
            type = "object",
            properties = new
            {
                actionSummary = new
                {
                    type = "string",
                    description = "Human-readable summary of this graphics operation in the user's conversation language for the Revit dockable activity pane (e.g. 'Highlighting rebar in red and making slab transparent')."
                },
                transactionName = new
                {
                    type = "string",
                    description = "Short human-readable transaction name in the user's conversation language for Revit Undo (e.g. 'Highlight Reinforcement', 'Bewehrung hervorheben')."
                },
                action = new
                {
                    type = "string",
                    description = "Graphic action to execute.",
                    @enum = new[] { "override_graphics", "reset_graphics", "isolate", "hide", "unhide", "reset_isolate", "reset_temporary_isolate", "set_rebar_presentation" }
                },
                elementIds = new
                {
                    type = "array",
                    items = new { type = "integer" },
                    description = "Array of element IDs to affect. Required for all actions except reset_isolate / reset_temporary_isolate, which reset the whole view's temporary hide/isolate mode and ignore this list."
                },
                viewId = new
                {
                    type = "integer",
                    description = "Optional View ID. Defaults to active view."
                },
                transparency = new
                {
                    type = "integer",
                    description = "Surface transparency percentage (0 = opaque, 100 = completely transparent)."
                },
                color = new
                {
                    type = "object",
                    description = "RGB projection/surface color: { r: 0..255, g: 0..255, b: 0..255 }.",
                    properties = new
                    {
                        r = new { type = "integer" },
                        g = new { type = "integer" },
                        b = new { type = "integer" }
                    },
                    required = new[] { "r", "g", "b" }
                },
                halftone = new
                {
                    type = "boolean",
                    description = "Whether to display element as halftone."
                },
                solidIn3D = new
                {
                    type = "boolean",
                    description = "For Rebar: display as solid in 3D view."
                },
                unobscuredInView = new
                {
                    type = "boolean",
                    description = "For Rebar: display unobscured (visible through host concrete)."
                }
            },
            required = new[] { "action" }
        };

        public async Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
        {
            var client = await context.Router.GetClientAsync(cancellationToken).ConfigureAwait(false);
            string json = arguments?.ToJsonString() ?? "{}";
            var req = JsonSerializer.Deserialize<VisualOverrideRequest>(json, context.JsonOptions) ?? new VisualOverrideRequest();
            var result = await client.VisualOverrideAsync(req, cancellationToken).ConfigureAwait(false);
            return context.FormatMcpTextResult(idValue, JsonSerializer.Serialize(result, context.JsonOptions));
        }
    }
}
