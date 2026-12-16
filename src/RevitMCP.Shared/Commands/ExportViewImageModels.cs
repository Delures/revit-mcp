using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    public class ExportViewImageRequest : IAgentAction
    {
        public long? ViewId { get; set; }
        public string? ViewName { get; set; }
        public string Format { get; set; } = "png"; // "png" or "jpeg"
        public int PixelSize { get; set; } = 1024;
        public bool ReturnBase64 { get; set; } = true;
        public bool SaveToDisk { get; set; } = false;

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

    public class ExportViewImageResult
    {
        public bool Success { get; set; } = true;
        public long ViewId { get; set; }
        public string ViewName { get; set; } = string.Empty;
        public string Format { get; set; } = "png";
        public string MimeType { get; set; } = "image/png";
        public int Width { get; set; }
        public int Height { get; set; }
        public long FileSizeBytes { get; set; }
        public string? SavedPath { get; set; }
        public string? Base64Data { get; set; }
        public string? ErrorMessage { get; set; }

        /// <summary>True when the image was exported through a temporary cropped duplicate of the view.</summary>
        public bool Cropped { get; set; }

        /// <summary>
        /// The crop window actually applied, in view UV mm. The exported image fits this box,
        /// so sub-windows of it can be used for further zoomed exports.
        /// </summary>
        public UvBoxMm? CropUvMm { get; set; }
    }
}
