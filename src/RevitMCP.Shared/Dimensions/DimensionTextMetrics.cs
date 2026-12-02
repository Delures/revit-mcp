using System;
using System.Collections.Generic;
using System.Linq;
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
        private const double LeaderOffsetAboveFactor = 1.5;
        private const double LeaderOffsetBelowFactor = 2.0;
        private const double LeaderMinLateralWidthFactor = 0.55;
        private const double LeaderMinLateralHeightFactor = 0.20;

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

        /// <summary>
        /// Safe perpendicular offset above the dimension line (in reading direction) for off-line leader placement.
        /// Since text origin sits at the bottom of glyphs, +1.5*H leaves clear daylight above inline text and ticks.
        /// </summary>
        public static double RecommendedLeaderOffsetAboveMm(double textHeightModelMm)
        {
            double effectiveHeight = textHeightModelMm > 0 ? textHeightModelMm : 250.0;
            return Math.Round(effectiveHeight * LeaderOffsetAboveFactor, 1);
        }

        /// <summary>
        /// Safe perpendicular offset below the dimension line (opposite reading direction) for off-line leader placement.
        /// Asymmetric (-2.0*H) because glyphs grow upward (+H) from their baseline toward the dimension line and ticks.
        /// </summary>
        public static double RecommendedLeaderOffsetBelowMm(double textHeightModelMm)
        {
            double effectiveHeight = textHeightModelMm > 0 ? textHeightModelMm : 250.0;
            return Math.Round(-effectiveHeight * LeaderOffsetBelowFactor, 1);
        }

        /// <summary>
        /// Minimum lateral shift along the dimension line when pulling text off-line onto a leader so the
        /// entire label stays strictly to one side of Origin and Revit's diagonal leader does not cross the digits.
        /// </summary>
        public static double MinLeaderLateralOffsetMm(double estimatedTextWidthMm, double textHeightModelMm)
        {
            double effectiveHeight = textHeightModelMm > 0 ? textHeightModelMm : 250.0;
            double effectiveWidth = Math.Max(0, estimatedTextWidthMm);
            return Math.Round(effectiveWidth * LeaderMinLateralWidthFactor + effectiveHeight * LeaderMinLateralHeightFactor, 1);
        }

        public static (UvOffsetMm bendOffsetMm, UvOffsetMm endOffsetMm) ComputeDefaultSpotOffsetsMm(
            int viewScale,
            bool isSectionOrElevation)
        {
            int scale = viewScale > 0 ? viewScale : 50;
            if (isSectionOrElevation)
            {
                // 9 mm bend and 21 mm end on paper (12 mm shelf; matches 450 / 1050 mm at 1:50)
                return (new UvOffsetMm(Math.Round(9.0 * scale, 1), 0),
                        new UvOffsetMm(Math.Round(21.0 * scale, 1), 0));
            }

            // Plan view: 6 mm diagonal leader + 12 mm horizontal shelf on paper
            double bend = Math.Round(6.0 * scale, 1);
            double end = Math.Round(18.0 * scale, 1);
            return (new UvOffsetMm(bend, bend), new UvOffsetMm(end, bend));
        }

        public static bool BoxesOverlap(UvBoxMm? a, UvBoxMm? b, double marginMm = 0)
        {
            if (a == null || b == null) return false;
            return !(a.MaxU + marginMm < b.MinU ||
                     b.MaxU + marginMm < a.MinU ||
                     a.MaxV + marginMm < b.MinV ||
                     b.MaxV + marginMm < a.MinV);
        }

        public static List<DimensionTypeInfo> FilterDimensionTypesForInspect(
            IEnumerable<DimensionTypeInfo>? allTypes,
            bool includeUnused,
            int fallbackPerStyleGroup = 5)
        {
            if (allTypes == null)
            {
                return new List<DimensionTypeInfo>();
            }

            var ordered = allTypes
                .Where(dt => dt != null)
                .OrderBy(dt => dt.StyleType ?? string.Empty)
                .ThenByDescending(dt => dt.UsedInProjectCount)
                .ThenBy(dt => dt.Name ?? string.Empty)
                .ToList();

            if (includeUnused)
            {
                return ordered;
            }

            int fallback = fallbackPerStyleGroup > 0 ? fallbackPerStyleGroup : 5;
            var filtered = new List<DimensionTypeInfo>();

            foreach (var group in ordered.GroupBy(dt =>
                string.Equals(dt.StyleType, "SpotElevation", StringComparison.OrdinalIgnoreCase)
                    ? "SpotElevation"
                    : "Linear"))
            {
                var used = group.Where(dt => dt.UsedInProjectCount > 0).ToList();
                if (used.Count > 0)
                {
                    filtered.AddRange(used);
                }
                else
                {
                    filtered.AddRange(group.Take(fallback));
                }
            }

            return filtered
                .OrderBy(dt => dt.StyleType ?? string.Empty)
                .ThenByDescending(dt => dt.UsedInProjectCount)
                .ThenBy(dt => dt.Name ?? string.Empty)
                .ToList();
        }
    }
}
