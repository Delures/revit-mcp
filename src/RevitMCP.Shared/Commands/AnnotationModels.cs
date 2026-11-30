using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    /// <summary>
    /// Modes supported by <c>create_annotations</c>.
    /// </summary>
    public static class AnnotationModes
    {
        public const string Dimension = "dimension";
        public const string Tag = "tag";
        public const string TextNote = "text_note";
    }

    /// <summary>
    /// How a witness reference is picked for an element.
    /// </summary>
    public static class AnnotationReferenceModes
    {
        /// <summary>Element reference (works for walls, grids, columns).</summary>
        public const string Element = "element";

        /// <summary>Planar face perpendicular to the dimension axis, facing the positive axis side.</summary>
        public const string Face = "face";

        /// <summary>Both planar faces perpendicular to the axis (measures element thickness).</summary>
        public const string BothFaces = "both_faces";

        /// <summary>Element reference first, face as a fallback.</summary>
        public const string Auto = "auto";
    }

    public class CreateAnnotationsRequest : IAgentTransactionAction
    {
        /// <summary>"dimension", "tag" or "text_note".</summary>
        public string Mode { get; set; } = AnnotationModes.Dimension;

        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
        public string? TransactionName { get; set; }

        /// <summary>View to annotate. Defaults to the active view.</summary>
        public long? ViewId { get; set; }

        // dimension
        /// <summary>"x" or "y" — the direction the chain measures along.</summary>
        public string Axis { get; set; } = "x";

        /// <summary>"max" or "min" — which side of the elements the dimension line is placed on.</summary>
        public string Side { get; set; } = "max";

        /// <summary>Distance in mm from the outermost element edge to the dimension line.</summary>
        public double OffsetMm { get; set; } = 1500;

        /// <summary>Elements to dimension. For tags — elements to tag.</summary>
        public List<long> ElementIds { get; set; } = new List<long>();

        /// <summary>Add every grid crossing the chain as an extra witness.</summary>
        public bool IncludeGrids { get; set; }

        /// <summary>Explicit grids to include, in addition to (or instead of) element references.</summary>
        public List<long>? GridIds { get; set; }

        public long? DimensionTypeId { get; set; }

        /// <summary>"auto", "element", "face" or "both_faces".</summary>
        public string ReferenceMode { get; set; } = AnnotationReferenceModes.Auto;

        // tag
        public long? TagTypeId { get; set; }
        public bool AddLeader { get; set; } = true;

        // tag / text_note
        /// <summary>Anchor point in mm (model coordinates). Required for text notes, optional for tags.</summary>
        public TransformPoint3D? Position { get; set; }

        // text_note
        public string? Text { get; set; }
        public long? TextNoteTypeId { get; set; }
    }

    public class AnnotationFailure
    {
        public long ElementId { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public class CreateAnnotationsResult
    {
        public bool Success { get; set; } = true;
        public string Mode { get; set; } = AnnotationModes.Dimension;
        public List<long> CreatedElementIds { get; set; } = new List<long>();
        public int CreatedCount { get; set; }
        public List<AnnotationFailure> Failures { get; set; } = new List<AnnotationFailure>();
        public string? ElementSummary { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// Request validation that does not depend on the Revit API. Kept in the shared assembly so the CLI
    /// reports usage errors without a round trip to Revit.
    /// </summary>
    public static class AnnotationRequestValidator
    {
        public static bool TryValidate(CreateAnnotationsRequest? request, out string? error)
        {
            error = null;

            if (request == null)
            {
                error = "Missing request payload.";
                return false;
            }

            string mode = (request.Mode ?? string.Empty).Trim().ToLowerInvariant();
            if (mode != AnnotationModes.Dimension && mode != AnnotationModes.Tag && mode != AnnotationModes.TextNote)
            {
                error = $"Unknown annotation mode '{request.Mode}'. Supported: dimension, tag, text_note.";
                return false;
            }

            if (mode == AnnotationModes.TextNote)
            {
                if (string.IsNullOrWhiteSpace(request.Text))
                {
                    error = "text_note requires a non-empty 'text'.";
                    return false;
                }

                if (request.Position == null)
                {
                    error = "text_note requires 'position' (x, y and optionally z in mm).";
                    return false;
                }

                return true;
            }

            bool hasElements = request.ElementIds != null && request.ElementIds.Count > 0;
            bool hasGrids = request.GridIds != null && request.GridIds.Count > 0;

            if (mode == AnnotationModes.Tag)
            {
                if (!hasElements)
                {
                    error = "tag requires at least one element id in 'elementIds'.";
                    return false;
                }

                return true;
            }

            // dimension
            string axis = (request.Axis ?? string.Empty).Trim().ToLowerInvariant();
            if (axis != "x" && axis != "y")
            {
                error = $"Global axis must be 'x' or 'y', got '{request.Axis}'.";
                return false;
            }

            string side = (request.Side ?? string.Empty).Trim().ToLowerInvariant();
            if (side != "max" && side != "min")
            {
                error = $"Side must be 'max' or 'min', got '{request.Side}'.";
                return false;
            }

            if (request.OffsetMm < -100000 || request.OffsetMm > 100000)
            {
                error = "Offset must stay within +/-100000 mm.";
                return false;
            }

            if (!hasElements && !hasGrids)
            {
                error = "dimension requires 'elementIds' and/or 'gridIds'.";
                return false;
            }

            string referenceMode = (request.ReferenceMode ?? string.Empty).Trim().ToLowerInvariant();
            if (referenceMode != AnnotationReferenceModes.Auto &&
                referenceMode != AnnotationReferenceModes.Element &&
                referenceMode != AnnotationReferenceModes.Face &&
                referenceMode != AnnotationReferenceModes.BothFaces)
            {
                error = $"Unknown reference mode '{request.ReferenceMode}'. Supported: auto, element, face, both_faces.";
                return false;
            }

            return true;
        }
    }
}
