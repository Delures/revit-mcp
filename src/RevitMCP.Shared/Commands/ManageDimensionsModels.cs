using System;
using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class UvPointMm
    {
        public double U { get; set; }
        public double V { get; set; }

        public UvPointMm() { }

        public UvPointMm(double u, double v)
        {
            U = u;
            V = v;
        }
    }

    public class UvOffsetMm
    {
        public double Du { get; set; }
        public double Dv { get; set; }

        public UvOffsetMm() { }

        public UvOffsetMm(double du, double dv)
        {
            Du = du;
            Dv = dv;
        }
    }

    public class UvBoxMm
    {
        public double MinU { get; set; }
        public double MinV { get; set; }
        public double MaxU { get; set; }
        public double MaxV { get; set; }
        public double WidthMm => Math.Round(Math.Max(0, MaxU - MinU), 2);
        public double HeightMm => Math.Round(Math.Max(0, MaxV - MinV), 2);
    }

    public class UvLineMm
    {
        public double StartU { get; set; }
        public double StartV { get; set; }
        public double EndU { get; set; }
        public double EndV { get; set; }
    }

    public class DimensionWitnessSpec
    {
        /// <summary>
        /// 'grid', 'level', 'reference_plane', 'face', 'edge', or 'family_ref'.
        /// </summary>
        public string Source { get; set; } = "face";

        public long ElementId { get; set; }
        public long? LinkInstanceId { get; set; }

        /// <summary>
        /// For source='face' or 'edge': 'min', 'max', or 'both'.
        /// </summary>
        public string? Side { get; set; }

        /// <summary>
        /// Position along measurement axis in view UV coordinates (mm) to pick nearest face/edge.
        /// </summary>
        public double? NearUvMm { get; set; }

        /// <summary>
        /// World point in mm to pick nearest face/edge.
        /// </summary>
        public TransformPoint3D? NearPointMm { get; set; }

        /// <summary>
        /// Exact planar face index (highest priority for source='face').
        /// </summary>
        public int? FaceIndex { get; set; }

        /// <summary>
        /// For source='family_ref': Left, Right, Front, Back, CenterLeftRight, CenterFrontBack, Top, Bottom, CenterElevation.
        /// </summary>
        public string? FamilyRefType { get; set; }

        public double ToleranceMm { get; set; } = 60.0;
        public string? Label { get; set; }
    }

    public class DimensionTextAdjustmentSpec
    {
        public int? SegmentIndex { get; set; }
        public UvOffsetMm? OffsetUvMm { get; set; }
        /// <summary>
        /// If true, resets the text to its default resting position on the dimension line
        /// (preserving Revit's text-to-line offset) before applying OffsetUvMm.
        /// </summary>
        public bool FromOrigin { get; set; }
        public UvPointMm? PositionUvMm { get; set; }
        public TransformPoint3D? PositionMm { get; set; }
        public bool Reset { get; set; }
        public string? Prefix { get; set; }
        public string? Suffix { get; set; }
        public string? Above { get; set; }
        public string? Below { get; set; }
    }

    public class LinearDimensionBatchItemSpec
    {
        public string? Label { get; set; }
        /// <summary>
        /// 'horizontal', 'vertical', or 'aligned'.
        /// </summary>
        public string Direction { get; set; } = "horizontal";
        public double? LineOffsetMm { get; set; }
        public UvPointMm? LineStartUvMm { get; set; }
        public UvPointMm? LineEndUvMm { get; set; }
        public TransformPoint3D? LineStartMm { get; set; }
        public TransformPoint3D? LineEndMm { get; set; }
        public List<DimensionWitnessSpec>? Witnesses { get; set; }
        public bool? SortWitnesses { get; set; }
        public double? DeduplicateToleranceMm { get; set; }
        public long? DimensionTypeId { get; set; }
        public string? DimensionTypeName { get; set; }
        public string? Prefix { get; set; }
        public string? Suffix { get; set; }
        public string? Above { get; set; }
        public string? Below { get; set; }
        public bool? AutoStagger { get; set; }
        public List<DimensionTextAdjustmentSpec>? TextAdjustments { get; set; }
    }

    public class AdjustDimensionBatchItemSpec
    {
        public string? Label { get; set; }
        public long DimensionId { get; set; }
        public bool? AutoStagger { get; set; }
        public List<DimensionTextAdjustmentSpec>? Adjustments { get; set; }
    }

    public class DimensionBatchItemResult
    {
        public int Index { get; set; }
        public string? Label { get; set; }
        public bool Success { get; set; }
        public long? DimensionId { get; set; }
        public int? NumberOfSegments { get; set; }
        public string? ValueString { get; set; }
        public List<string>? SegmentValues { get; set; }
        public bool? AutoStaggered { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public class DimensionTextOverlapInfo
    {
        public long DimensionIdA { get; set; }
        public int SegmentIndexA { get; set; }
        public string ValueA { get; set; } = string.Empty;
        public long DimensionIdB { get; set; }
        public int SegmentIndexB { get; set; }
        public string ValueB { get; set; } = string.Empty;
        public bool IsSameDimension { get; set; }
        public double OverlapDepthMm { get; set; }
        public UvPointMm? MidpointUvMm { get; set; }
    }

    public class ManageDimensionsRequest : IAgentTransactionAction
    {
        public string Action { get; set; } = "inspect";
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
        public string? TransactionName { get; set; }

        public long? ViewId { get; set; }

        // Inspect options
        public bool IncludeExistingDimensions { get; set; } = true;
        public bool IncludeDimensionTypes { get; set; } = true;
        public bool IncludeUnusedDimensionTypes { get; set; } = false;
        public int MaxExistingDimensions { get; set; } = 100;
        public bool IncludeDatums { get; set; } = true;
        public bool IncludeLinks { get; set; } = true;

        // Shared type selectors
        public long? DimensionTypeId { get; set; }
        public string? DimensionTypeName { get; set; }

        // create_linear options
        public string Direction { get; set; } = "horizontal";
        public double? LineOffsetMm { get; set; }
        public UvPointMm? LineStartUvMm { get; set; }
        public UvPointMm? LineEndUvMm { get; set; }
        public TransformPoint3D? LineStartMm { get; set; }
        public TransformPoint3D? LineEndMm { get; set; }
        public List<DimensionWitnessSpec>? Witnesses { get; set; }
        public bool SortWitnesses { get; set; } = true;
        public double DeduplicateToleranceMm { get; set; } = 0.5;
        public string? Prefix { get; set; }
        public string? Suffix { get; set; }
        public string? Above { get; set; }
        public string? Below { get; set; }

        /// <summary>
        /// Automatically separate tight/overlapping segment labels within a linear dimension
        /// (inline along the dimension line first, then diagonal-safe off-line leaders).
        /// Default: true for create_linear / create_linear_batch, false for adjust_text / adjust_text_batch.
        /// </summary>
        public bool? AutoStagger { get; set; }

        public List<DimensionTextAdjustmentSpec>? TextAdjustments { get; set; }

        // Batch options (create_linear_batch / adjust_text_batch)
        public List<LinearDimensionBatchItemSpec>? Items { get; set; }
        public List<AdjustDimensionBatchItemSpec>? AdjustItems { get; set; }
        public bool ContinueOnError { get; set; } = true;
        public bool DetectOverlaps { get; set; } = true;
        public int MaxOverlaps { get; set; } = 50;

        // create_spot_elevation options
        public long? ElementId { get; set; }
        public long? LinkInstanceId { get; set; }
        public string? Side { get; set; } = "top";
        public TransformPoint3D? NearPointMm { get; set; }
        public UvPointMm? OriginUvMm { get; set; }
        public TransformPoint3D? OriginMm { get; set; }
        public bool HasLeader { get; set; } = true;
        public UvOffsetMm? BendOffsetUvMm { get; set; }
        public UvOffsetMm? EndOffsetUvMm { get; set; }

        // adjust_text options
        public long? DimensionId { get; set; }
        public List<DimensionTextAdjustmentSpec>? Adjustments { get; set; }
    }

    public class ViewFrameInfo
    {
        public TransformPoint3D OriginMm { get; set; } = new TransformPoint3D();
        public TransformPoint3D RightDirection { get; set; } = new TransformPoint3D(1, 0, 0);
        public TransformPoint3D UpDirection { get; set; } = new TransformPoint3D(0, 1, 0);
        public TransformPoint3D ViewDirection { get; set; } = new TransformPoint3D(0, 0, 1);
        public UvBoxMm? CropUvMm { get; set; }
    }

    public class DimensionTypeInfo
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string StyleType { get; set; } = string.Empty;
        public double TextSizePaperMm { get; set; }
        public double TextHeightModelMm { get; set; }
        public double TextWidthScale { get; set; } = 1.0;
        public string? FontName { get; set; }
        public int UsedInProjectCount { get; set; }
    }

    public class ViewRangeInfo
    {
        public double? TopMm { get; set; }
        public double? CutPlaneMm { get; set; }
        public double? BottomMm { get; set; }
        public double? ViewDepthMm { get; set; }
    }

    public class ViewDatumInfo
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Orientation { get; set; } = string.Empty;
        public string? CoordAxis { get; set; }
        public double? CoordUvMm { get; set; }
        public double? ElevationMm { get; set; }
    }

    public class ViewLinkInfo
    {
        public long LinkInstanceId { get; set; }
        public string Name { get; set; } = string.Empty;
        public bool IsLoaded { get; set; }
        public bool VisibleInView { get; set; }
        public TransformPoint3D? OriginMm { get; set; }
    }

    public class DimensionSegmentInfo
    {
        public int Index { get; set; }
        public double ValueMm { get; set; }
        public string ValueString { get; set; } = string.Empty;
        public UvPointMm? OriginUvMm { get; set; }
        public UvPointMm? TextPositionUvMm { get; set; }
        public UvPointMm? LeaderEndUvMm { get; set; }
        public bool IsTextAdjustable { get; set; }
        public double EstimatedTextWidthMm { get; set; }
        public double TextHeightModelMm { get; set; }
        public bool FitsInSegment { get; set; }
        public double RecommendedStaggerStepMm { get; set; }
    }

    public class ExistingDimensionInfo
    {
        public long Id { get; set; }
        public string StyleType { get; set; } = string.Empty;
        public string TypeName { get; set; } = string.Empty;
        public int NumberOfSegments { get; set; }
        public string? ValueString { get; set; }
        public UvBoxMm? BboxUvMm { get; set; }
        public List<DimensionSegmentInfo> Segments { get; set; } = new List<DimensionSegmentInfo>();
    }

    public class ResolvedWitnessInfo
    {
        public int Index { get; set; }
        public string? Label { get; set; }
        public string Source { get; set; } = string.Empty;
        public long ElementId { get; set; }
        public long? LinkInstanceId { get; set; }
        public double AxisPositionUvMm { get; set; }
        public string StableRepresentation { get; set; } = string.Empty;
    }

    public class ManageDimensionsResult
    {
        public bool Success { get; set; } = true;
        public string Action { get; set; } = string.Empty;
        public long ViewId { get; set; }
        public string ViewName { get; set; } = string.Empty;
        public string ViewType { get; set; } = string.Empty;
        public int Scale { get; set; }

        public long? DimensionId { get; set; }
        public string? TypeName { get; set; }
        public int? NumberOfSegments { get; set; }
        public bool? IsChain { get; set; }
        public string? ValueString { get; set; }

        public UvLineMm? LineUvMm { get; set; }
        public UvBoxMm? BboxUvMm { get; set; }

        public UvPointMm? OriginUvMm { get; set; }
        public UvPointMm? ShoulderUvMm { get; set; }
        public UvPointMm? EndUvMm { get; set; }

        public ViewFrameInfo? ViewFrame { get; set; }
        public bool? DimensionsCategoryHidden { get; set; }
        public bool? SpotElevationsCategoryHidden { get; set; }
        public string? ViewTemplateName { get; set; }
        public ViewRangeInfo? ViewRangeMm { get; set; }
        public List<DimensionTypeInfo>? DimensionTypes { get; set; }
        public List<ExistingDimensionInfo>? ExistingDimensions { get; set; }
        public List<ViewDatumInfo>? Grids { get; set; }
        public List<ViewDatumInfo>? Levels { get; set; }
        public List<ViewDatumInfo>? ReferencePlanes { get; set; }
        public List<ViewLinkInfo>? Links { get; set; }
        public List<ResolvedWitnessInfo>? ResolvedWitnesses { get; set; }
        public List<DimensionSegmentInfo>? Segments { get; set; }

        // Batch & overlap telemetry
        public int? TotalRequested { get; set; }
        public int? SucceededCount { get; set; }
        public int? FailedCount { get; set; }
        public List<DimensionBatchItemResult>? BatchResults { get; set; }
        public List<DimensionTextOverlapInfo>? TextOverlaps { get; set; }
        public int? TotalOverlapCount { get; set; }

        public List<WarningRecord>? Warnings { get; set; }
        public string? ErrorMessage { get; set; }
    }
}
