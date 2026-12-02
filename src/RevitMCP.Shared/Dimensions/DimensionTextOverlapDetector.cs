using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Dimensions
{
    public sealed class DimensionLabelBoxInput
    {
        public long DimensionId { get; set; }
        public int SegmentIndex { get; set; }
        public string ValueString { get; set; } = string.Empty;
        public UvPointMm? TextPositionUvMm { get; set; }
        public double EstimatedTextWidthMm { get; set; }
        public double TextHeightModelMm { get; set; }
        public double LineDirU { get; set; } = 1.0;
        public double LineDirV { get; set; } = 0.0;
    }

    /// <summary>
    /// Detects 2D oriented bounding-box overlaps among dimension text labels in view UV space.
    /// Uses 4-axis Separating Axis Theorem (SAT) so angled, horizontal, and vertical dimensions
    /// are checked accurately without false positives from witness lines.
    /// </summary>
    public static class DimensionTextOverlapDetector
    {
        private readonly struct LabelObb
        {
            public readonly long DimensionId;
            public readonly int SegmentIndex;
            public readonly string ValueString;
            public readonly double CenterU;
            public readonly double CenterV;
            public readonly double AlongU;
            public readonly double AlongV;
            public readonly double PerpU;
            public readonly double PerpV;
            public readonly double HalfAlong;
            public readonly double HalfPerp;
            public readonly double Height;
            public readonly double MinU;
            public readonly double MaxU;
            public readonly double MinV;
            public readonly double MaxV;

            public LabelObb(DimensionLabelBoxInput input)
            {
                DimensionId = input.DimensionId;
                SegmentIndex = input.SegmentIndex;
                ValueString = input.ValueString ?? string.Empty;

                DimensionTextStaggerPlanner.CanonicalizeDirection(
                    input.LineDirU, input.LineDirV,
                    out AlongU, out AlongV, out PerpU, out PerpV);

                Height = input.TextHeightModelMm;
                HalfAlong = 0.5 * input.EstimatedTextWidthMm;
                HalfPerp = 0.5 * input.TextHeightModelMm;

                // TextPosition sits on the baseline facing the dimension line; glyphs extend along +perp by H.
                double baseU = input.TextPositionUvMm!.U;
                double baseV = input.TextPositionUvMm!.V;
                CenterU = baseU + HalfPerp * PerpU;
                CenterV = baseV + HalfPerp * PerpV;

                double extentU = HalfAlong * Math.Abs(AlongU) + HalfPerp * Math.Abs(PerpU);
                double extentV = HalfAlong * Math.Abs(AlongV) + HalfPerp * Math.Abs(PerpV);
                MinU = CenterU - extentU;
                MaxU = CenterU + extentU;
                MinV = CenterV - extentV;
                MaxV = CenterV + extentV;
            }
        }

        public static (List<DimensionTextOverlapInfo> Overlaps, int TotalCount) DetectOverlaps(
            IReadOnlyList<DimensionLabelBoxInput>? labels,
            HashSet<long>? focusDimensionIds = null,
            int maxOverlaps = 50,
            double minPenetrationRatio = 0.05)
        {
            if (labels == null || labels.Count < 2)
            {
                return (new List<DimensionTextOverlapInfo>(), 0);
            }

            var obbs = new List<LabelObb>(labels.Count);
            foreach (var item in labels)
            {
                if (item == null || item.TextPositionUvMm == null ||
                    item.EstimatedTextWidthMm <= 0 || item.TextHeightModelMm <= 0)
                {
                    continue;
                }

                obbs.Add(new LabelObb(item));
            }

            if (obbs.Count < 2)
            {
                return (new List<DimensionTextOverlapInfo>(), 0);
            }

            bool hasFocus = focusDimensionIds != null && focusDimensionIds.Count > 0;
            double ratio = minPenetrationRatio > 0 ? minPenetrationRatio : 0.0;
            var all = new List<DimensionTextOverlapInfo>();

            for (int i = 0; i < obbs.Count; i++)
            {
                LabelObb a = obbs[i];
                for (int j = i + 1; j < obbs.Count; j++)
                {
                    LabelObb b = obbs[j];

                    if (hasFocus && !focusDimensionIds!.Contains(a.DimensionId) && !focusDimensionIds.Contains(b.DimensionId))
                    {
                        continue;
                    }

                    if (a.MaxU <= b.MinU || b.MaxU <= a.MinU || a.MaxV <= b.MinV || b.MaxV <= a.MinV)
                    {
                        continue;
                    }

                    if (!TryComputeSatPenetration(a, b, out double minPen))
                    {
                        continue;
                    }

                    double minAllowedPen = ratio * Math.Min(a.Height, b.Height);
                    if (minPen < minAllowedPen)
                    {
                        continue;
                    }

                    all.Add(new DimensionTextOverlapInfo
                    {
                        DimensionIdA = a.DimensionId,
                        SegmentIndexA = a.SegmentIndex,
                        ValueA = a.ValueString,
                        DimensionIdB = b.DimensionId,
                        SegmentIndexB = b.SegmentIndex,
                        ValueB = b.ValueString,
                        IsSameDimension = a.DimensionId == b.DimensionId,
                        OverlapDepthMm = Math.Round(minPen, 1),
                        MidpointUvMm = new UvPointMm(
                            Math.Round((a.CenterU + b.CenterU) * 0.5, 1),
                            Math.Round((a.CenterV + b.CenterV) * 0.5, 1))
                    });
                }
            }

            all.Sort((x, y) =>
            {
                int cmp = y.OverlapDepthMm.CompareTo(x.OverlapDepthMm);
                if (cmp != 0) return cmp;
                cmp = x.DimensionIdA.CompareTo(y.DimensionIdA);
                if (cmp != 0) return cmp;
                cmp = x.DimensionIdB.CompareTo(y.DimensionIdB);
                if (cmp != 0) return cmp;
                cmp = x.SegmentIndexA.CompareTo(y.SegmentIndexA);
                return cmp != 0 ? cmp : x.SegmentIndexB.CompareTo(y.SegmentIndexB);
            });

            int totalCount = all.Count;
            int limit = maxOverlaps > 0 ? maxOverlaps : 50;
            List<DimensionTextOverlapInfo> result = totalCount > limit
                ? all.Take(limit).ToList()
                : all;

            return (result, totalCount);
        }

        private static bool TryComputeSatPenetration(LabelObb a, LabelObb b, out double minPenetration)
        {
            double du = b.CenterU - a.CenterU;
            double dv = b.CenterV - a.CenterV;
            minPenetration = double.MaxValue;

            // Test the 4 local axes of the two oriented boxes.
            if (!TestAxis(a, b, du, dv, a.AlongU, a.AlongV, ref minPenetration)) return false;
            if (!TestAxis(a, b, du, dv, a.PerpU, a.PerpV, ref minPenetration)) return false;
            if (!TestAxis(a, b, du, dv, b.AlongU, b.AlongV, ref minPenetration)) return false;
            if (!TestAxis(a, b, du, dv, b.PerpU, b.PerpV, ref minPenetration)) return false;

            return true;
        }

        private static bool TestAxis(
            LabelObb a,
            LabelObb b,
            double du,
            double dv,
            double axU,
            double axV,
            ref double minPenetration)
        {
            double dist = Math.Abs(du * axU + dv * axV);
            double projA = a.HalfAlong * Math.Abs(a.AlongU * axU + a.AlongV * axV)
                         + a.HalfPerp * Math.Abs(a.PerpU * axU + a.PerpV * axV);
            double projB = b.HalfAlong * Math.Abs(b.AlongU * axU + b.AlongV * axV)
                         + b.HalfPerp * Math.Abs(b.PerpU * axU + b.PerpV * axV);

            double pen = projA + projB - dist;
            if (pen <= 0)
            {
                return false;
            }

            if (pen < minPenetration)
            {
                minPenetration = pen;
            }

            return true;
        }
    }
}
