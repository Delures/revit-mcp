using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    public class ExportViewDxfRequest : IAgentAction
    {
        public long? ViewId { get; set; }
        public string? ViewName { get; set; }

        [JsonPropertyName("outputPath")]
        public string? OutputFilePath { get; set; }
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }

        /// <summary>
        /// Optional crop window ("AutoCAD window") in view UV coordinates (mm):
        /// U along view RightDirection, V along UpDirection, origin at view.Origin —
        /// the same frame manage_dimensions reports in ViewFrameInfo.
        /// Mutually exclusive with <see cref="CropElementIds"/>.
        /// </summary>
        public UvBoxMm? CropUvMm { get; set; }

        /// <summary>
        /// Alternative crop window: union of these elements' bounding boxes in the target view,
        /// expanded by <see cref="CropMarginMm"/>. Mutually exclusive with <see cref="CropUvMm"/>.
        /// </summary>
        public List<long>? CropElementIds { get; set; }

        /// <summary>Margin (mm) added around CropElementIds boxes on every side. Default 500.</summary>
        public double CropMarginMm { get; set; } = 500;
    }

    public class ExportViewDxfResult
    {
        public bool Success { get; set; } = true;
        public long ViewId { get; set; }
        public string ViewName { get; set; } = string.Empty;

        /// <summary>Absolute path of the exported ASCII DXF file (millimeters).</summary>
        public string? SavedPath { get; set; }

        public long FileSizeBytes { get; set; }
        public string? ErrorMessage { get; set; }

        /// <summary>True when the DXF was exported through a temporary cropped duplicate of the view.</summary>
        public bool Cropped { get; set; }

        /// <summary>
        /// The crop window actually applied, in view UV mm. NOTE: this does NOT change the DXF
        /// coordinate frame (see <see cref="DxfOriginUvMm"/>); cropping only culls elements that lie
        /// fully outside the window — intersecting geometry is exported untrimmed.
        /// </summary>
        public UvBoxMm? CropUvMm { get; set; }

        /// <summary>
        /// View-UV coordinates (mm) of the DXF origin (0,0). Revit writes DXF in the project's world
        /// coordinate system (origin at the internal origin point), projected onto the view's
        /// RightDirection (X) and UpDirection (Y) — NOT in the view's local UV frame and NOT relative
        /// to the crop corner. To convert a DXF point (X,Y) to the view UV frame used by
        /// manage_dimensions / cropUvMm: U = X + DxfOriginUvMm.U, V = Y + DxfOriginUvMm.V.
        /// The frame is independent of the crop window.
        /// </summary>
        public UvPointMm? DxfOriginUvMm { get; set; }

        /// <summary>
        /// Absolute path of the sidecar JSON (<c>&lt;dxfName&gt;.elements.json</c>, written next to the DXF)
        /// that maps every DXF entity to its Revit ElementId (plus type/category ids). Read it to correlate
        /// DXF geometry with Revit elements without parsing raw DXF XDATA. Null only if map generation failed.
        /// </summary>
        public string? ElementMapPath { get; set; }

        /// <summary>Number of DXF entities described in the element map.</summary>
        public int EntityCount { get; set; }

        /// <summary>Number of distinct Revit elements referenced by the element map.</summary>
        public int ElementCount { get; set; }
    }
}
