using System;
using System.Collections.Generic;
using System.Linq;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Shared.Dimensions
{
    public sealed class StaggerSegmentInput
    {
        public int SegmentIndex { get; set; }
        public UvPointMm OriginUvMm { get; set; } = new UvPointMm();
        public double ValueMm { get; set; }
        public double EstimatedTextWidthMm { get; set; }
        public double TextHeightModelMm { get; set; }
        public bool FitsInSegment { get; set; }
        public bool IsTextAdjustable { get; set; } = true;
    }

    /// <summary>
    /// Deterministic 1D+2D text collision resolver within a single linear dimension or chain.
    /// Places tight labels inline along the dimension line first (no leader), and falls back to
    /// diagonal-safe off-line leaders (never dAlong == 0, asymmetric +1.5*H / -2.0*H clearance).
    /// </summary>
    public static class DimensionTextStaggerPlanner
    {
        private readonly struct PlacedBox
        {
            public readonly double MinAlong;
            public readonly double MaxAlong;
            public readonly double MinPerp;
            public readonly double MaxPerp;

            public PlacedBox(double minAlong, double maxAlong, double minPerp, double maxPerp)
            {
                MinAlong = minAlong;
                MaxAlong = maxAlong;
                MinPerp = minPerp;
                MaxPerp = maxPerp;
            }
        }

        private sealed class OrderedSeg
        {
            public StaggerSegmentInput Input { get; }
            public int SortedPos { get; set; }
            public double CenterAlong { get; }
            public double LeftEdge { get; }
            public double RightEdge { get; }
            public double Width { get; }
            public double Height { get; }

            public OrderedSeg(StaggerSegmentInput input, double centerAlong)
            {
                Input = input;
                CenterAlong = centerAlong;
                double span = Math.Max(0, input.ValueMm);
                LeftEdge = centerAlong - span * 0.5;
                RightEdge = centerAlong + span * 0.5;
                Height = input.TextHeightModelMm > 0 ? input.TextHeightModelMm : 250.0;
                Width = input.EstimatedTextWidthMm > 0
                    ? input.EstimatedTextWidthMm
                    : DimensionTextMetrics.EstimateTextWidthMm("000", Height, 0.9);
            }
        }

        private static void CanonicalizeDirection(
            double lineDirU,
            double lineDirV,
            out double alongU,
            out double alongV,
            out double perpU,
            out double perpV)
        {
            // Canonicalize along axis so horizontal points +U and vertical points +V.
            double len = Math.Sqrt(lineDirU * lineDirU + lineDirV * lineDirV);
            alongU = len > 1e-6 ? lineDirU / len : 1.0;
            alongV = len > 1e-6 ? lineDirV / len : 0.0;
            if (alongU < -1e-6 || (Math.Abs(alongU) <= 1e-6 && alongV < 0))
            {
                alongU = -alongU;
                alongV = -alongV;
            }

            // Reading "up" perpendicular vector: H -> (0, +1), V -> (-1, 0).
            perpU = -alongV;
            perpV = alongU;
        }

        /// <summary>
        /// Determines whether the dimension's witness extension lines lie predominantly on the
        /// +perpAbove side (+1) or -perpAbove side (-1) using its unstaggered UV bounding box,
        /// returning the opposite (witness-free) side preference:
        /// +1 = prefer +perpAbove, -1 = prefer -perpAbove, 0 = symmetric/neutral.
        /// </summary>
        public static int ComputePreferredPerpSign(
            UvBoxMm? unstaggeredBbox,
            UvPointMm? lineOrigin,
            double lineDirU,
            double lineDirV,
            double textHeightModelMm)
        {
            if (unstaggeredBbox == null || lineOrigin == null)
            {
                return 0;
            }

            CanonicalizeDirection(lineDirU, lineDirV, out _, out _, out double perpU, out double perpV);

            double linePerp = lineOrigin.U * perpU + lineOrigin.V * perpV;
            double[] us = { unstaggeredBbox.MinU, unstaggeredBbox.MaxU };
            double[] vs = { unstaggeredBbox.MinV, unstaggeredBbox.MaxV };

            double minPerp = double.MaxValue;
            double maxPerp = double.MinValue;
            foreach (double u in us)
            {
                foreach (double v in vs)
                {
                    double p = u * perpU + v * perpV;
                    if (p < minPerp) minPerp = p;
                    if (p > maxPerp) maxPerp = p;
                }
            }

            double h = textHeightModelMm > 0 ? textHeightModelMm : 250.0;
            // Subtract resting text height from +perpAbove extent (text sits on the reading-up side of the line).
            double witnessAbove = Math.Max(0, (maxPerp - linePerp) - h);
            double witnessBelow = Math.Max(0, linePerp - minPerp);
            double threshold = Math.Max(200.0, h);

            if (witnessAbove > witnessBelow + threshold)
            {
                return -1;
            }
            if (witnessBelow > witnessAbove + threshold)
            {
                return 1;
            }
            return 0;
        }

        public static List<DimensionTextAdjustmentSpec> ComputeAdjustments(
            IReadOnlyList<StaggerSegmentInput> segments,
            double lineDirU,
            double lineDirV,
            bool fromOrigin,
            ISet<int>? excludedSegmentIndices = null,
            int preferredPerpSign = 0)
        {
            var result = new List<DimensionTextAdjustmentSpec>();
            if (segments == null || segments.Count == 0)
            {
                return result;
            }

            CanonicalizeDirection(lineDirU, lineDirV, out double alongU, out double alongV, out double perpU, out double perpV);

            bool IsExcluded(int segIdx) => excludedSegmentIndices != null && excludedSegmentIndices.Contains(segIdx);

            // Single-segment fast path
            if (segments.Count == 1)
            {
                var single = segments[0];
                if (!single.FitsInSegment && single.IsTextAdjustable && !IsExcluded(single.SegmentIndex))
                {
                    double h = single.TextHeightModelMm > 0 ? single.TextHeightModelMm : 250.0;
                    double w = single.EstimatedTextWidthMm > 0
                        ? single.EstimatedTextWidthMm
                        : DimensionTextMetrics.EstimateTextWidthMm("000", h, 0.9);
                    double dAlong = -(Math.Max(0, single.ValueMm) * 0.5 + w * 0.5 + 0.30 * h);
                    result.Add(BuildAdjustment(single.SegmentIndex, dAlong, 0, alongU, alongV, perpU, perpV, fromOrigin));
                }
                return result;
            }

            var ordered = segments
                .Select(s =>
                {
                    double u = s.OriginUvMm?.U ?? 0;
                    double v = s.OriginUvMm?.V ?? 0;
                    return new OrderedSeg(s, u * alongU + v * alongV);
                })
                .OrderBy(o => o.CenterAlong)
                .ToList();

            for (int i = 0; i < ordered.Count; i++)
            {
                ordered[i].SortedPos = i;
            }

            double minChainEdge = ordered[0].LeftEdge;
            double maxChainEdge = ordered[ordered.Count - 1].RightEdge;
            double refH = ordered.Max(o => o.Height);
            double gapAlong = refH * 0.22;
            double gapPerp = refH * 0.25;

            var placed = new List<PlacedBox>();
            var resolvedPositions = new HashSet<int>();

            // Seed resting boxes for fitting segments and explicitly excluded segments.
            foreach (var seg in ordered)
            {
                if (seg.Input.FitsInSegment || !seg.Input.IsTextAdjustable || IsExcluded(seg.Input.SegmentIndex))
                {
                    placed.Add(MakeBox(seg, 0, 0));
                    resolvedPositions.Add(seg.SortedPos);
                }
            }

            bool OverlapsAnyPlaced(PlacedBox candidate)
            {
                foreach (var p in placed)
                {
                    bool overlapAlong = !(candidate.MaxAlong + gapAlong < p.MinAlong || p.MaxAlong + gapAlong < candidate.MinAlong);
                    bool overlapPerp = !(candidate.MaxPerp + gapPerp < p.MinPerp || p.MaxPerp + gapPerp < candidate.MinPerp);
                    if (overlapAlong && overlapPerp)
                    {
                        return true;
                    }
                }
                return false;
            }

            bool CollidesWithUnresolvedWitnessZone(OrderedSeg self, PlacedBox candidate)
            {
                double pad = self.Height * 0.05;
                foreach (var other in ordered)
                {
                    if (other.SortedPos == self.SortedPos) continue;
                    if (resolvedPositions.Contains(other.SortedPos)) continue;
                    // Allow moving past chain exterior cleanly.
                    if (candidate.MaxAlong < minChainEdge || candidate.MinAlong > maxChainEdge) continue;

                    if (!(candidate.MaxAlong < other.LeftEdge - pad || candidate.MinAlong > other.RightEdge + pad))
                    {
                        return true;
                    }
                }
                return false;
            }

            // Sub-pass A: Place tight segments inline along the dimension line (dPerp = 0) whenever clean room exists.
            // Prioritize outer ends and segments adjacent to fitting neighbors first so they claim free inline space cleanly.
            var tightQueue = ordered
                .Where(o => !resolvedPositions.Contains(o.SortedPos))
                .OrderByDescending(o =>
                {
                    bool isOuter = o.SortedPos == 0 || o.SortedPos == ordered.Count - 1;
                    bool leftFits = o.SortedPos > 0 && ordered[o.SortedPos - 1].Input.FitsInSegment;
                    bool rightFits = o.SortedPos < ordered.Count - 1 && ordered[o.SortedPos + 1].Input.FitsInSegment;
                    return (isOuter ? 2 : 0) + (leftFits || rightFits ? 1 : 0);
                })
                .ThenBy(o => o.SortedPos)
                .ToList();

            foreach (var seg in tightQueue)
            {
                double leftInline = -(seg.Input.ValueMm * 0.5 + seg.Width * 0.5 + 0.30 * seg.Height);
                double rightInline = +(seg.Input.ValueMm * 0.5 + seg.Width * 0.5 + 0.30 * seg.Height);

                var inlineDirs = OrderInlineCandidates(seg, ordered, leftInline, rightInline);
                foreach (double dAlong in inlineDirs)
                {
                    var box = MakeBox(seg, dAlong, 0);
                    if (!OverlapsAnyPlaced(box) && !CollidesWithUnresolvedWitnessZone(seg, box))
                    {
                        placed.Add(box);
                        resolvedPositions.Add(seg.SortedPos);
                        result.Add(BuildAdjustment(seg.Input.SegmentIndex, dAlong, 0, alongU, alongV, perpU, perpV, fromOrigin));
                        break;
                    }
                }
            }

            // Sub-pass B: Place remaining squeezed tight segments off-line on diagonal-safe leaders.
            int clusterLeaderIndex = 0;
            foreach (var seg in ordered)
            {
                if (resolvedPositions.Contains(seg.SortedPos)) continue;

                double h = seg.Height;
                double w = seg.Width;
                double minLat = DimensionTextMetrics.MinLeaderLateralOffsetMm(w, h);
                double extLat = Math.Round(minLat + w * 0.55 + h * 0.15, 1);

                double above1 = DimensionTextMetrics.RecommendedLeaderOffsetAboveMm(h);
                double below1 = DimensionTextMetrics.RecommendedLeaderOffsetBelowMm(h);
                double above2 = Math.Round(h * 2.95, 1);
                double below2 = Math.Round(-h * 3.45, 1);

                bool preferLeftLat = ShouldPreferLeftLateral(seg, ordered);
                double lat1 = preferLeftLat ? -minLat : minLat;
                double lat2 = preferLeftLat ? minLat : -minLat;
                double ext1 = preferLeftLat ? -extLat : extLat;
                double ext2 = preferLeftLat ? extLat : -extLat;

                bool preferAboveFirst = preferredPerpSign > 0
                    ? true
                    : (preferredPerpSign < 0 ? false : (clusterLeaderIndex % 2) == 0);
                clusterLeaderIndex++;

                var candidates = BuildLeaderCandidates(
                    lat1, lat2, ext1, ext2,
                    above1, below1, above2, below2,
                    preferAboveFirst,
                    strictPrimarySideFirst: preferredPerpSign != 0);

                double chosenAlong = lat1;
                double chosenPerp = preferAboveFirst ? above1 : below1;
                bool found = false;

                foreach (var (ca, cp) in candidates)
                {
                    var box = MakeBox(seg, ca, cp);
                    if (!OverlapsAnyPlaced(box))
                    {
                        chosenAlong = ca;
                        chosenPerp = cp;
                        placed.Add(box);
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    placed.Add(MakeBox(seg, chosenAlong, chosenPerp));
                }

                resolvedPositions.Add(seg.SortedPos);
                result.Add(BuildAdjustment(seg.Input.SegmentIndex, chosenAlong, chosenPerp, alongU, alongV, perpU, perpV, fromOrigin));
            }

            return result;
        }

        private static List<double> OrderInlineCandidates(
            OrderedSeg seg,
            List<OrderedSeg> ordered,
            double leftInline,
            double rightInline)
        {
            int pos = seg.SortedPos;
            if (pos == 0)
            {
                return new List<double> { leftInline, rightInline };
            }
            if (pos == ordered.Count - 1)
            {
                return new List<double> { rightInline, leftInline };
            }

            var prev = ordered[pos - 1];
            var next = ordered[pos + 1];

            if (!prev.Input.FitsInSegment && next.Input.FitsInSegment)
            {
                return new List<double> { rightInline, leftInline };
            }
            if (prev.Input.FitsInSegment && !next.Input.FitsInSegment)
            {
                return new List<double> { leftInline, rightInline };
            }

            if (next.Input.ValueMm > prev.Input.ValueMm + 1e-3)
            {
                return new List<double> { rightInline, leftInline };
            }

            return new List<double> { leftInline, rightInline };
        }

        private static bool ShouldPreferLeftLateral(OrderedSeg seg, List<OrderedSeg> ordered)
        {
            int pos = seg.SortedPos;
            if (pos == 0) return true;
            if (pos == ordered.Count - 1) return false;

            double prevVal = ordered[pos - 1].Input.ValueMm;
            double nextVal = ordered[pos + 1].Input.ValueMm;
            if (Math.Abs(prevVal - nextVal) > 10.0)
            {
                return prevVal > nextVal;
            }

            return (pos % 2) == 1;
        }

        private static List<(double dAlong, double dPerp)> BuildLeaderCandidates(
            double lat1, double lat2,
            double ext1, double ext2,
            double above1, double below1,
            double above2, double below2,
            bool preferAboveFirst,
            bool strictPrimarySideFirst)
        {
            double tier1A = preferAboveFirst ? above1 : below1;
            double tier1B = preferAboveFirst ? below1 : above1;
            double tier2A = preferAboveFirst ? above2 : below2;
            double tier2B = preferAboveFirst ? below2 : above2;

            if (strictPrimarySideFirst)
            {
                // Exhaust all witness-free tiers (primary side) before ever crossing onto the witness side.
                return new List<(double, double)>
                {
                    (lat1, tier1A),
                    (lat2, tier1A),
                    (ext1, tier1A),
                    (ext2, tier1A),
                    (lat1, tier2A),
                    (lat2, tier2A),
                    (lat1, tier1B),
                    (lat2, tier1B),
                    (ext1, tier1B),
                    (ext2, tier1B),
                    (lat1, tier2B),
                    (lat2, tier2B)
                };
            }

            return new List<(double, double)>
            {
                (lat1, tier1A),
                (lat2, tier1A),
                (lat1, tier1B),
                (lat2, tier1B),
                (ext1, tier1A),
                (ext2, tier1A),
                (ext1, tier1B),
                (ext2, tier1B),
                (lat1, tier2A),
                (lat2, tier2A),
                (lat1, tier2B),
                (lat2, tier2B)
            };
        }

        private static PlacedBox MakeBox(OrderedSeg seg, double dAlong, double dPerp)
        {
            double c = seg.CenterAlong + dAlong;
            return new PlacedBox(c - seg.Width * 0.5, c + seg.Width * 0.5, dPerp, dPerp + seg.Height);
        }

        private static DimensionTextAdjustmentSpec BuildAdjustment(
            int segIndex,
            double dAlong,
            double dPerp,
            double alongU,
            double alongV,
            double perpU,
            double perpV,
            bool fromOrigin)
        {
            double du = Math.Round(dAlong * alongU + dPerp * perpU, 1);
            double dv = Math.Round(dAlong * alongV + dPerp * perpV, 1);
            return new DimensionTextAdjustmentSpec
            {
                SegmentIndex = segIndex,
                OffsetUvMm = new UvOffsetMm(du, dv),
                FromOrigin = fromOrigin
            };
        }
    }
}
