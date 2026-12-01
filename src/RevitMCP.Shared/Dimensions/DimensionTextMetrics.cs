using System;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Dimensions
{
    /// <summary>
    /// Pure dimension text sizing and overlap heuristics calibrated on Revit 2023 ISOCPEUR annotations.
    /// </summary>
    public static class DimensionTextMetrics
    {
        private const double AverageCharWidthRatio = 0.65;
        private const double SegmentFitSafetyFactor = 1.15;
        private const double StaggerStepFactor = 1.35;

        public static double ComputeTextHeightModelMm(double textSizePaperMm, int viewScale)
        {
            double effectivePaper = textSizePaperMm > 0 ? textSizePaperMm : 2.5;
            int effectiveScale = viewScale > 0 ? viewScale : 1;
            return Math.Round(effectivePaper * effectiveScale, 2);
        }

        public static double EstimateTextWidthMm(string? valueString, double textHeightModelMm, double widthScale = 1.0)
        {
            if (string.IsNullOrEmpty(valueString) || textHeightModelMm <= 0)
            {
                return 0;
            }

            double effectiveWidthScale = widthScale > 0 ? widthScale : 1.0;
            double width = valueString!.Length * textHeightModelMm * effectiveWidthScale * AverageCharWidthRatio;
            return Math.Round(width, 2);
        }

        public static bool FitsInSegment(double segmentValueMm, double estimatedTextWidthMm)
        {
            if (estimatedTextWidthMm <= 0) return true;
            return segmentValueMm >= estimatedTextWidthMm * SegmentFitSafetyFactor;
        }

        public static double RecommendedStaggerStepMm(double textHeightModelMm)
        {
            double effectiveHeight = textHeightModelMm > 0 ? textHeightModelMm : 250.0;
            return Math.Round(effectiveHeight * StaggerStepFactor, 1);
        }

        public static bool BoxesOverlap(UvBoxMm? a, UvBoxMm? b, double marginMm = 0)
        {
            if (a == null || b == null) return false;
            return !(a.MaxU + marginMm < b.MinU ||
                     b.MaxU + marginMm < a.MinU ||
                     a.MaxV + marginMm < b.MinV ||
                     b.MaxV + marginMm < a.MinV);
        }
    }
}
