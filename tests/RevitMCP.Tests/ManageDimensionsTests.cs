using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using RevitMCP.Cli.Mcp;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Dimensions;
using RevitMCP.Shared.Scripting;
using RevitMCP.Shared.Utils;
using Xunit;

namespace RevitMCP.Tests
{
    public class ManageDimensionsTests
    {
        private static readonly JsonSerializerOptions CamelOpts = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        [Fact]
        public void Request_And_Result_Serialization_Roundtrip_All_Actions()
        {
            var inspectReq = new ManageDimensionsRequest
            {
                Action = "inspect",
                ViewId = 2826816,
                IncludeExistingDimensions = true,
                IncludeDimensionTypes = true,
                MaxExistingDimensions = 50
            };

            var dInspect = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(inspectReq, CamelOpts), CamelOpts);
            Assert.NotNull(dInspect);
            Assert.Equal("inspect", dInspect!.Action);
            Assert.Equal(2826816, dInspect.ViewId);
            Assert.Equal(50, dInspect.MaxExistingDimensions);

            var linearReq = new ManageDimensionsRequest
            {
                Action = "create_linear",
                ViewId = 3535172,
                Direction = "vertical",
                LineOffsetMm = 16400,
                DimensionTypeName = "00.Точн 3 знака (прозр)",
                Witnesses = new List<DimensionWitnessSpec>
                {
                    new DimensionWitnessSpec { Source = "face", ElementId = 2946906, Side = "both", Label = "op1" },
                    new DimensionWitnessSpec { Source = "grid", ElementId = 2812297, Label = "1/В" },
                    new DimensionWitnessSpec { Source = "face", ElementId = 3440137, LinkInstanceId = 3488017, NearUvMm = -246 }
                },
                TextAdjustments = new List<DimensionTextAdjustmentSpec>
                {
                    new DimensionTextAdjustmentSpec
                    {
                        SegmentIndex = 1,
                        OffsetUvMm = new UvOffsetMm(450, -320),
                        FromOrigin = true
                    }
                }
            };

            var dLinear = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(linearReq, CamelOpts), CamelOpts);
            Assert.NotNull(dLinear);
            Assert.Equal("create_linear", dLinear!.Action);
            Assert.Equal("vertical", dLinear.Direction);
            Assert.Equal(3, dLinear.Witnesses?.Count);
            Assert.Equal(3488017, dLinear.Witnesses![2].LinkInstanceId);
            Assert.Equal(450, dLinear.TextAdjustments![0].OffsetUvMm!.Du);

            var spotReq = new ManageDimensionsRequest
            {
                Action = "create_spot_elevation",
                ElementId = 2808165,
                Side = "top",
                OriginUvMm = new UvPointMm(450, -100),
                BendOffsetUvMm = new UvOffsetMm(450, 0),
                EndOffsetUvMm = new UvOffsetMm(1050, 0),
                HasLeader = true
            };

            var dSpot = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(spotReq, CamelOpts), CamelOpts);
            Assert.NotNull(dSpot);
            Assert.Equal("create_spot_elevation", dSpot!.Action);
            Assert.Equal(2808165, dSpot.ElementId);
            Assert.Equal(1050, dSpot.EndOffsetUvMm!.Du);

            var adjReq = new ManageDimensionsRequest
            {
                Action = "adjust_text",
                DimensionId = 3535191,
                Adjustments = new List<DimensionTextAdjustmentSpec>
                {
                    new DimensionTextAdjustmentSpec { SegmentIndex = 0, OffsetUvMm = new UvOffsetMm(-450, 0) },
                    new DimensionTextAdjustmentSpec { SegmentIndex = 2, Reset = true, Below = "в свету" }
                }
            };

            var dAdj = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(adjReq, CamelOpts), CamelOpts);
            Assert.NotNull(dAdj);
            Assert.Equal(3535191, dAdj!.DimensionId);
            Assert.Equal(2, dAdj.Adjustments?.Count);
            Assert.True(dAdj.Adjustments![1].Reset);

            var result = new ManageDimensionsResult
            {
                Success = true,
                Action = "create_linear",
                DimensionId = 999,
                BboxUvMm = new UvBoxMm { MinU = 0, MinV = -100, MaxU = 1000, MaxV = 250 },
                Segments = new List<DimensionSegmentInfo>
                {
                    new DimensionSegmentInfo
                    {
                        Index = 0,
                        ValueMm = 1000,
                        ValueString = "1000",
                        FitsInSegment = true,
                        RecommendedStaggerStepMm = 337.5
                    }
                }
            };

            var dRes = JsonSerializer.Deserialize<ManageDimensionsResult>(
                JsonSerializer.Serialize(result, CamelOpts), CamelOpts);
            Assert.NotNull(dRes);
            Assert.Equal(1000, dRes!.BboxUvMm!.WidthMm);
            Assert.Equal(350, dRes.BboxUvMm.HeightMm);
            Assert.Single(dRes.Segments!);
        }

        [Fact]
        public void ViewCoordinateFrame_Plan_Section_And_45Deg_Transform_Roundtrip()
        {
            // 1. Plan view at Z = -100mm
            var plan = ViewCoordinateFrame.PlanXY(-100);
            var uvPlan = plan.WorldToUvMm(3200, -2800, 500);
            Assert.Equal(3200, uvPlan.U, 3);
            Assert.Equal(-2800, uvPlan.V, 3);
            var worldPlan = plan.UvToWorldMm(uvPlan);
            Assert.Equal(3200, worldPlan.X, 3);
            Assert.Equal(-2800, worldPlan.Y, 3);
            Assert.Equal(-100, worldPlan.Z, 3);

            // 2. Section view looking along +X (Right = +Y, Up = +Z, ViewDir = +X)
            var sec = new ViewCoordinateFrame(
                new TransformPoint3D(8289, 12721, -350),
                new TransformPoint3D(0, 1, 0),
                new TransformPoint3D(0, 0, 1),
                new TransformPoint3D(1, 0, 0));

            var uvSec = sec.WorldToUvMm(9000, 14721, 150);
            Assert.Equal(2000, uvSec.U, 3);
            Assert.Equal(500, uvSec.V, 3);

            var projSec = sec.ProjectToViewPlaneMm(9000, 14721, 150);
            Assert.Equal(8289, projSec.X, 3);
            Assert.Equal(14721, projSec.Y, 3);
            Assert.Equal(150, projSec.Z, 3);

            // 3. 45-degree rotated section
            double s = 1.0 / Math.Sqrt(2.0);
            var rotSec = new ViewCoordinateFrame(
                new TransformPoint3D(0, 0, 0),
                new TransformPoint3D(s, s, 0),
                new TransformPoint3D(0, 0, 1),
                new TransformPoint3D(-s, s, 0));

            var wRot = rotSec.UvToWorldMm(1000, 250);
            var backRot = rotSec.WorldToUvMm(wRot);
            Assert.Equal(1000, backRot.U, 3);
            Assert.Equal(250, backRot.V, 3);

            var box = rotSec.WorldAabbToUvBoxMm(
                new TransformPoint3D(0, 0, 0),
                new TransformPoint3D(1000, 1000, 500));
            Assert.NotNull(box);
            Assert.Equal(0, box!.MinV, 2);
            Assert.Equal(500, box.MaxV, 2);
            Assert.True(box.MaxU > 1414 && box.MaxU < 1415);
        }

        [Fact]
        public void LinkReferenceNormalizer_Fixes_Revit2023_And_Preserves_Valid_Strings()
        {
            const string broken2023 = "5b418f06-dd66-4553-8694-4da3a5de6a2c-00353911:RVTLINK/5b418f06-dd66-4553-8694-4da3a5de6a2c-00353910:3437602:1:SURFACE";
            const string expected = "5b418f06-dd66-4553-8694-4da3a5de6a2c-00353911:0:RVTLINK:3437602:1:SURFACE";

            Assert.Equal(expected, LinkReferenceNormalizer.NormalizeStableRepresentation(broken2023));
            Assert.Equal(expected, LinkReferenceNormalizer.NormalizeStableRepresentation(expected));

            const string hostFace = "b8a06aab-94bb-4a9f-976f-92607d82721d-002ad965:2:SURFACE";
            Assert.Equal(hostFace, LinkReferenceNormalizer.NormalizeStableRepresentation(hostFace));
            Assert.Equal(string.Empty, LinkReferenceNormalizer.NormalizeStableRepresentation(null));
        }

        [Fact]
        public void DimensionTextMetrics_Calculates_Fits_Stagger_And_Overlaps()
        {
            double h100 = DimensionTextMetrics.ComputeTextHeightModelMm(2.5, 100);
            Assert.Equal(250, h100);

            double w100 = DimensionTextMetrics.EstimateTextWidthMm("100", h100, 0.9);
            Assert.True(w100 > 400 && w100 < 500);
            Assert.False(DimensionTextMetrics.FitsInSegment(100, w100));
            Assert.True(DimensionTextMetrics.FitsInSegment(3200, DimensionTextMetrics.EstimateTextWidthMm("3200", h100, 0.9)));

            double stagger = DimensionTextMetrics.RecommendedStaggerStepMm(h100);
            Assert.True(stagger >= 325);

            var a = new UvBoxMm { MinU = 0, MinV = 0, MaxU = 500, MaxV = 250 };
            var b = new UvBoxMm { MinU = 450, MinV = 200, MaxU = 900, MaxV = 450 };
            var c = new UvBoxMm { MinU = 600, MinV = 0, MaxU = 900, MaxV = 250 };
            Assert.True(DimensionTextMetrics.BoxesOverlap(a, b));
            Assert.False(DimensionTextMetrics.BoxesOverlap(a, c));
        }

        [Fact]
        public void HumanFriendlyNaming_Handles_Dimensions_Category()
        {
            Assert.Equal("MCP: Create Dimension", HumanFriendlyNaming.ResolveTransactionName(null, "create_linear", "dimensions"));
            Assert.Equal("Inspecting view dimensions", HumanFriendlyNaming.ResolveActivitySummary(null, "inspect", "dimensions"));
            Assert.Equal("Creating linear dimension (4 items)", HumanFriendlyNaming.ResolveActivitySummary(null, "create_linear", "dimensions", 4));
        }

        [Fact]
        public void AutoStagger_Serialization_And_LeaderMetrics()
        {
            var reqTrue = new ManageDimensionsRequest { Action = "create_linear", AutoStagger = true };
            var reqFalse = new ManageDimensionsRequest { Action = "create_linear", AutoStagger = false };
            var reqNull = new ManageDimensionsRequest { Action = "create_linear" };

            Assert.True(JsonSerializer.Deserialize<ManageDimensionsRequest>(JsonSerializer.Serialize(reqTrue, CamelOpts), CamelOpts)!.AutoStagger);
            Assert.False(JsonSerializer.Deserialize<ManageDimensionsRequest>(JsonSerializer.Serialize(reqFalse, CamelOpts), CamelOpts)!.AutoStagger);
            Assert.Null(JsonSerializer.Deserialize<ManageDimensionsRequest>(JsonSerializer.Serialize(reqNull, CamelOpts), CamelOpts)!.AutoStagger);

            Assert.Equal(375.0, DimensionTextMetrics.RecommendedLeaderOffsetAboveMm(250));
            Assert.Equal(-500.0, DimensionTextMetrics.RecommendedLeaderOffsetBelowMm(250));
            Assert.True(DimensionTextMetrics.MinLeaderLateralOffsetMm(438.75, 250) > 280.0);
        }

        [Fact]
        public void StaggerPlanner_Leaves_Wide_Chain_Untouched()
        {
            var segs = BuildTestChain(horizontal: true, new[] { 3200.0, 4930.0, 1890.0, 2290.0 });
            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(segs, 1, 0, fromOrigin: false);
            Assert.Empty(adj);
        }

        [Fact]
        public void StaggerPlanner_Single_Tight_Segment_Moves_Inline()
        {
            var segs = BuildTestChain(horizontal: true, new[] { 100.0 });
            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(segs, 1, 0, fromOrigin: false);
            var item = Assert.Single(adj);
            Assert.Equal(0, item.SegmentIndex);
            Assert.Equal(0, item.OffsetUvMm!.Dv);
            Assert.True(item.OffsetUvMm.Du < -200);
        }

        [Fact]
        public void StaggerPlanner_Outer_Contour_Ties_Move_Outward_Inline_Even_When_Reversed()
        {
            // Horizontal [100, 20120, 100]
            var hSegs = BuildTestChain(horizontal: true, new[] { 100.0, 20120.0, 100.0 });
            var hAdj = DimensionTextStaggerPlanner.ComputeAdjustments(hSegs, 1, 0, fromOrigin: false);
            Assert.Equal(2, hAdj.Count);
            var h0 = Assert.Single(hAdj, a => a.SegmentIndex == 0);
            var h2 = Assert.Single(hAdj, a => a.SegmentIndex == 2);
            Assert.Equal(0, h0.OffsetUvMm!.Dv);
            Assert.Equal(0, h2.OffsetUvMm!.Dv);
            Assert.True(h0.OffsetUvMm.Du < -200);
            Assert.True(h2.OffsetUvMm.Du > 200);

            // Vertical [100, 32420, 100] with reversed Revit segment order (top-down segment indices!)
            var vSegs = BuildTestChain(horizontal: false, new[] { 100.0, 32420.0, 100.0 });
            vSegs[0].SegmentIndex = 2;
            vSegs[2].SegmentIndex = 0;
            var vAdj = DimensionTextStaggerPlanner.ComputeAdjustments(vSegs, 0, 1, fromOrigin: false);
            Assert.Equal(2, vAdj.Count);
            var bottom = Assert.Single(vAdj, a => a.SegmentIndex == 2);
            var top = Assert.Single(vAdj, a => a.SegmentIndex == 0);
            Assert.Equal(0, bottom.OffsetUvMm!.Du);
            Assert.Equal(0, top.OffsetUvMm!.Du);
            Assert.True(bottom.OffsetUvMm.Dv < -200);
            Assert.True(top.OffsetUvMm.Dv > 200);
        }

        [Fact]
        public void StaggerPlanner_Symmetric_Tight_Pair_Separates_Inline_Into_Wide_Neighbors()
        {
            var segs = BuildTestChain(horizontal: true, new[] { 2080.0, 100.0, 100.0, 3980.0 });
            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(segs, 1, 0, fromOrigin: false);
            Assert.Equal(2, adj.Count);
            var s1 = Assert.Single(adj, a => a.SegmentIndex == 1);
            var s2 = Assert.Single(adj, a => a.SegmentIndex == 2);
            Assert.Equal(0, s1.OffsetUvMm!.Dv);
            Assert.Equal(0, s2.OffsetUvMm!.Dv);
            Assert.True(s1.OffsetUvMm.Du < -200);
            Assert.True(s2.OffsetUvMm.Du > 200);
            AssertNoPlacedOverlaps(segs, adj, horizontal: true);
        }

        [Fact]
        public void StaggerPlanner_Stairwell_Core_Uses_DiagonalSafe_Leader_For_Squeezed_Segment()
        {
            // Mirrors real [2080, 100, 100, 640, 180, 2340] core layout
            var segs = BuildTestChain(horizontal: true, new[] { 2080.0, 100.0, 100.0, 640.0, 180.0, 2340.0 });
            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(segs, 1, 0, fromOrigin: false);

            var s1 = Assert.Single(adj, a => a.SegmentIndex == 1);
            var s2 = Assert.Single(adj, a => a.SegmentIndex == 2);
            var s4 = Assert.Single(adj, a => a.SegmentIndex == 4);

            Assert.Equal(0, s1.OffsetUvMm!.Dv);
            Assert.True(s1.OffsetUvMm.Du < -200);

            Assert.Equal(0, s4.OffsetUvMm!.Dv);
            Assert.True(s4.OffsetUvMm.Du > 200);

            double minLat = DimensionTextMetrics.MinLeaderLateralOffsetMm(segs[2].EstimatedTextWidthMm, segs[2].TextHeightModelMm);
            Assert.True(Math.Abs(s2.OffsetUvMm!.Du) >= minLat);
            Assert.True(s2.OffsetUvMm.Dv >= 375.0 || s2.OffsetUvMm.Dv <= -500.0);

            AssertNoPlacedOverlaps(segs, adj, horizontal: true);
        }

        [Fact]
        public void StaggerPlanner_Four_Segment_Tight_Cluster_All_NonOverlapping_And_DiagonalSafe()
        {
            var segs = BuildTestChain(horizontal: false, new[] { 200.0, 100.0, 100.0, 200.0 });
            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(segs, 0, -1, fromOrigin: false);
            Assert.Equal(4, adj.Count);

            var s0 = Assert.Single(adj, a => a.SegmentIndex == 0);
            var s3 = Assert.Single(adj, a => a.SegmentIndex == 3);
            Assert.Equal(0, s0.OffsetUvMm!.Du);
            Assert.Equal(0, s3.OffsetUvMm!.Du);

            foreach (int innerIdx in new[] { 1, 2 })
            {
                var si = Assert.Single(adj, a => a.SegmentIndex == innerIdx);
                double minLat = DimensionTextMetrics.MinLeaderLateralOffsetMm(segs[innerIdx].EstimatedTextWidthMm, segs[innerIdx].TextHeightModelMm);
                Assert.True(Math.Abs(si.OffsetUvMm!.Dv) >= minLat);
                Assert.True(si.OffsetUvMm.Du <= -375.0 || si.OffsetUvMm.Du >= 500.0);
            }

            AssertNoPlacedOverlaps(segs, adj, horizontal: false);
        }

        [Fact]
        public void StaggerPlanner_Respects_Excluded_Segments()
        {
            var segs = BuildTestChain(horizontal: true, new[] { 100.0, 20120.0, 100.0 });
            var excluded = new HashSet<int> { 0 };
            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(segs, 1, 0, fromOrigin: false, excluded);
            var only = Assert.Single(adj);
            Assert.Equal(2, only.SegmentIndex);
        }

        [Fact]
        public void ComputePreferredPerpSign_Detects_WitnessFree_Side()
        {
            // Vertical opening chain at u=16800, witnesses extending left to u=15390 -> prefer RIGHT (+U = -perpAbove)
            int openingsSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                new UvBoxMm { MinU = 15390, MaxU = 16950, MinV = 6850, MaxV = 7750 },
                new UvPointMm(16800, 7100),
                0, 1, 250);
            Assert.Equal(-1, openingsSign);

            // Horizontal bottom contour at v=-900, slab extends up to v=17365 -> prefer DOWN (-V = -1)
            int bottomSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                new UvBoxMm { MinU = -265, MaxU = 20385, MinV = -1050, MaxV = 17365 },
                new UvPointMm(10060, -900),
                1, 0, 250);
            Assert.Equal(-1, bottomSign);

            // Horizontal top contour at v=33200, slab extends down to v=32620 -> prefer UP (+V = +1)
            int topSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                new UvBoxMm { MinU = -265, MaxU = 20385, MinV = 32620, MaxV = 33688 },
                new UvPointMm(10060, 33200),
                1, 0, 250);
            Assert.Equal(1, topSign);

            // Symmetric interior chain at v=13150 -> neutral (0)
            int interiorSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                new UvBoxMm { MinU = -265, MaxU = 20385, MinV = 12720, MaxV = 14020 },
                new UvPointMm(10060, 13150),
                1, 0, 250);
            Assert.Equal(0, interiorSign);

            // Large-scale 1:20 detail view (h = 50 mm): short 120 mm witness above must be detected (-1)
            int detailSign = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                new UvBoxMm { MinU = 0, MaxU = 1000, MinV = -30, MaxV = 170 },
                new UvPointMm(500, 0),
                1, 0, 50);
            Assert.Equal(-1, detailSign);
        }

        [Fact]
        public void DimensionTextMetrics_DefaultSpotOffsets_Scale_With_ViewScale()
        {
            var (bend20, end20) = DimensionTextMetrics.ComputeDefaultSpotOffsetsMm(20, isSectionOrElevation: true);
            Assert.Equal(180, bend20.Du);
            Assert.Equal(0, bend20.Dv);
            Assert.Equal(420, end20.Du);
            Assert.Equal(0, end20.Dv);

            var (bend50, end50) = DimensionTextMetrics.ComputeDefaultSpotOffsetsMm(50, isSectionOrElevation: true);
            Assert.Equal(450, bend50.Du);
            Assert.Equal(1050, end50.Du);

            var (bendPlan, endPlan) = DimensionTextMetrics.ComputeDefaultSpotOffsetsMm(100, isSectionOrElevation: false);
            Assert.Equal(600, bendPlan.Du);
            Assert.Equal(600, bendPlan.Dv);
            Assert.Equal(1800, endPlan.Du);
            Assert.Equal(600, endPlan.Dv);
        }

        [Fact]
        public void StaggerPlanner_Four_Segment_Tight_Cluster_Prefers_WitnessFree_Side()
        {
            // Mirrors zoom3_openings: vertical [200, 100, 100, 200] at u=16800 with horizontal witnesses on the left (-1 => +U)
            var segs = BuildTestChain(horizontal: false, new[] { 200.0, 100.0, 100.0, 200.0 });
            int pref = DimensionTextStaggerPlanner.ComputePreferredPerpSign(
                new UvBoxMm { MinU = -410, MaxU = 1150, MinV = -50, MaxV = 750 },
                new UvPointMm(1000, 100),
                0, 1, 250);
            Assert.Equal(-1, pref);

            var adj = DimensionTextStaggerPlanner.ComputeAdjustments(
                segs, 0, 1, fromOrigin: false, excludedSegmentIndices: null, preferredPerpSign: pref);
            Assert.Equal(4, adj.Count);

            var s1 = Assert.Single(adj, a => a.SegmentIndex == 1);
            var s2 = Assert.Single(adj, a => a.SegmentIndex == 2);
            Assert.True(s1.OffsetUvMm!.Du >= 500.0);
            Assert.True(s2.OffsetUvMm!.Du >= 500.0);
            Assert.True(s1.OffsetUvMm.Dv < -280.0);
            Assert.True(s2.OffsetUvMm.Dv > 280.0);

            AssertNoPlacedOverlaps(segs, adj, horizontal: false);
        }

        private static List<StaggerSegmentInput> BuildTestChain(bool horizontal, double[] valuesMm)
        {
            var list = new List<StaggerSegmentInput>();
            double cursor = 0;
            const double h = 250.0;
            for (int i = 0; i < valuesMm.Length; i++)
            {
                double val = valuesMm[i];
                double center = cursor + val * 0.5;
                cursor += val;

                double w = DimensionTextMetrics.EstimateTextWidthMm($"{val:F0}", h, 0.9);
                list.Add(new StaggerSegmentInput
                {
                    SegmentIndex = i,
                    OriginUvMm = horizontal ? new UvPointMm(center, 1000) : new UvPointMm(1000, center),
                    ValueMm = val,
                    EstimatedTextWidthMm = w,
                    TextHeightModelMm = h,
                    FitsInSegment = DimensionTextMetrics.FitsInSegment(val, w),
                    IsTextAdjustable = true
                });
            }
            return list;
        }

        private static void AssertNoPlacedOverlaps(
            List<StaggerSegmentInput> segs,
            List<DimensionTextAdjustmentSpec> adjustments,
            bool horizontal)
        {
            var byIdx = new Dictionary<int, DimensionTextAdjustmentSpec>();
            foreach (var a in adjustments) byIdx[a.SegmentIndex ?? 0] = a;

            var boxes = new List<UvBoxMm>();
            foreach (var s in segs)
            {
                double du = byIdx.TryGetValue(s.SegmentIndex, out var a) && a.OffsetUvMm != null ? a.OffsetUvMm.Du : 0;
                double dv = byIdx.TryGetValue(s.SegmentIndex, out a) && a.OffsetUvMm != null ? a.OffsetUvMm.Dv : 0;
                double cx = s.OriginUvMm.U + du;
                double cy = s.OriginUvMm.V + dv;

                if (horizontal)
                {
                    boxes.Add(new UvBoxMm
                    {
                        MinU = cx - s.EstimatedTextWidthMm * 0.5,
                        MaxU = cx + s.EstimatedTextWidthMm * 0.5,
                        MinV = cy,
                        MaxV = cy + s.TextHeightModelMm
                    });
                }
                else
                {
                    boxes.Add(new UvBoxMm
                    {
                        MinU = cx - s.TextHeightModelMm,
                        MaxU = cx,
                        MinV = cy - s.EstimatedTextWidthMm * 0.5,
                        MaxV = cy + s.EstimatedTextWidthMm * 0.5
                    });
                }
            }

            for (int i = 0; i < boxes.Count; i++)
            {
                for (int j = i + 1; j < boxes.Count; j++)
                {
                    Assert.False(
                        DimensionTextMetrics.BoxesOverlap(boxes[i], boxes[j], marginMm: 40.0),
                        $"Segments {i} and {j} overlap!");
                }
            }
        }

        [Fact]
        public void Request_And_Result_Serialization_Roundtrip_Batch_And_Overlaps()
        {
            var batchReq = new ManageDimensionsRequest
            {
                Action = "create_linear_batch",
                ViewId = 2826816,
                DimensionTypeName = "00.Точн 3 знака (прозр)",
                ContinueOnError = true,
                DetectOverlaps = true,
                MaxOverlaps = 25,
                Items = new List<LinearDimensionBatchItemSpec>
                {
                    new LinearDimensionBatchItemSpec
                    {
                        Label = "Pylon-1 X",
                        Direction = "horizontal",
                        LineOffsetMm = 450,
                        AutoStagger = true,
                        Witnesses = new List<DimensionWitnessSpec>
                        {
                            new DimensionWitnessSpec { Source = "face", ElementId = 3170009, LinkInstanceId = 2844499, Side = "both" }
                        }
                    }
                }
            };

            var dBatch = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(batchReq, CamelOpts), CamelOpts);
            Assert.NotNull(dBatch);
            Assert.Equal("create_linear_batch", dBatch!.Action);
            Assert.True(dBatch.ContinueOnError);
            Assert.True(dBatch.DetectOverlaps);
            Assert.Equal(25, dBatch.MaxOverlaps);
            Assert.Single(dBatch.Items!);
            Assert.Equal("Pylon-1 X", dBatch.Items![0].Label);
            Assert.Equal(2844499, dBatch.Items[0].Witnesses![0].LinkInstanceId);

            var adjBatchReq = new ManageDimensionsRequest
            {
                Action = "adjust_text_batch",
                AutoStagger = true,
                AdjustItems = new List<AdjustDimensionBatchItemSpec>
                {
                    new AdjustDimensionBatchItemSpec
                    {
                        Label = "Chain-1",
                        DimensionId = 3548621,
                        Adjustments = new List<DimensionTextAdjustmentSpec>
                        {
                            new DimensionTextAdjustmentSpec { SegmentIndex = 1, FromOrigin = true, OffsetUvMm = new UvOffsetMm(300, 0) }
                        }
                    }
                }
            };

            var dAdjBatch = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(adjBatchReq, CamelOpts), CamelOpts);
            Assert.NotNull(dAdjBatch);
            Assert.Equal("adjust_text_batch", dAdjBatch!.Action);
            Assert.Single(dAdjBatch.AdjustItems!);
            Assert.Equal(3548621, dAdjBatch.AdjustItems![0].DimensionId);

            var batchRes = new ManageDimensionsResult
            {
                Success = true,
                Action = "create_linear_batch",
                TotalRequested = 2,
                SucceededCount = 1,
                FailedCount = 1,
                TotalOverlapCount = 1,
                BatchResults = new List<DimensionBatchItemResult>
                {
                    new DimensionBatchItemResult
                    {
                        Index = 0,
                        Label = "OK",
                        Success = true,
                        DimensionId = 5001,
                        NumberOfSegments = 2,
                        SegmentValues = new List<string> { "1200", "100" },
                        AutoStaggered = true
                    },
                    new DimensionBatchItemResult
                    {
                        Index = 1,
                        Label = "Bad",
                        Success = false,
                        ErrorMessage = "No faces"
                    }
                },
                TextOverlaps = new List<DimensionTextOverlapInfo>
                {
                    new DimensionTextOverlapInfo
                    {
                        DimensionIdA = 5001,
                        SegmentIndexA = 1,
                        ValueA = "100",
                        DimensionIdB = 5002,
                        SegmentIndexB = 0,
                        ValueB = "200",
                        IsSameDimension = false,
                        OverlapDepthMm = 120.5,
                        MidpointUvMm = new UvPointMm(1250, 6100)
                    }
                }
            };

            var dRes = JsonSerializer.Deserialize<ManageDimensionsResult>(
                JsonSerializer.Serialize(batchRes, CamelOpts), CamelOpts);
            Assert.NotNull(dRes);
            Assert.Equal(2, dRes!.TotalRequested);
            Assert.Equal(1, dRes.SucceededCount);
            Assert.Equal(1, dRes.FailedCount);
            Assert.Equal(1, dRes.TotalOverlapCount);
            Assert.Equal(2, dRes.BatchResults![0].SegmentValues!.Count);
            Assert.Equal(120.5, dRes.TextOverlaps![0].OverlapDepthMm);
        }

        [Fact]
        public void HumanFriendlyNaming_Covers_Batch_Dimension_Actions()
        {
            Assert.Equal("MCP: Create Dimensions (Batch)", HumanFriendlyNaming.ResolveTransactionName(null, "create_linear_batch", "dimensions"));
            Assert.Equal("MCP: Adjust Dimension Texts (Batch)", HumanFriendlyNaming.ResolveTransactionName(null, "adjust_text_batch", "dimensions"));
            Assert.Equal("Creating dimensions (12 items)", HumanFriendlyNaming.ResolveActivitySummary(null, "create_linear_batch", "dimensions", 12));
            Assert.Equal("Adjusting dimension texts (8 items)", HumanFriendlyNaming.ResolveActivitySummary(null, "adjust_text_batch", "dimensions", 8));
        }

        [Fact]
        public void OverlapDetector_Detects_Horizontal_SameLine_And_CrossDim_Collision()
        {
            var labels = new List<DimensionLabelBoxInput>
            {
                new DimensionLabelBoxInput
                {
                    DimensionId = 1001,
                    SegmentIndex = 0,
                    ValueString = "100",
                    TextPositionUvMm = new UvPointMm(1000, 500),
                    EstimatedTextWidthMm = 438.75,
                    TextHeightModelMm = 250,
                    LineDirU = 1,
                    LineDirV = 0
                },
                new DimensionLabelBoxInput
                {
                    DimensionId = 1002,
                    SegmentIndex = 0,
                    ValueString = "200",
                    TextPositionUvMm = new UvPointMm(1150, 550),
                    EstimatedTextWidthMm = 438.75,
                    TextHeightModelMm = 250,
                    LineDirU = 1,
                    LineDirV = 0
                }
            };

            var (overlaps, total) = DimensionTextOverlapDetector.DetectOverlaps(labels);
            Assert.Equal(1, total);
            var ov = Assert.Single(overlaps);
            Assert.False(ov.IsSameDimension);
            Assert.True(ov.OverlapDepthMm >= 199.0);
        }

        [Fact]
        public void OverlapDetector_Respects_Vertical_Perp_Left_Side()
        {
            // Vertical dim at U=2000: text extends left along perp = (-1, 0), so U in [1750, 2000].
            // A horizontal box just to the right (U in [2050, 2500]) must NOT collide; one to the left (U in [1600, 1950]) MUST collide.
            var vert = new DimensionLabelBoxInput
            {
                DimensionId = 2001,
                SegmentIndex = 0,
                ValueString = "180",
                TextPositionUvMm = new UvPointMm(2000, 3000),
                EstimatedTextWidthMm = 440,
                TextHeightModelMm = 250,
                LineDirU = 0,
                LineDirV = 1
            };
            var rightSafe = new DimensionLabelBoxInput
            {
                DimensionId = 2002,
                SegmentIndex = 0,
                ValueString = "100",
                TextPositionUvMm = new UvPointMm(2300, 2900),
                EstimatedTextWidthMm = 440,
                TextHeightModelMm = 250,
                LineDirU = 1,
                LineDirV = 0
            };
            var leftClash = new DimensionLabelBoxInput
            {
                DimensionId = 2003,
                SegmentIndex = 0,
                ValueString = "100",
                TextPositionUvMm = new UvPointMm(1700, 2900),
                EstimatedTextWidthMm = 440,
                TextHeightModelMm = 250,
                LineDirU = 1,
                LineDirV = 0
            };

            var (safeOverlaps, _) = DimensionTextOverlapDetector.DetectOverlaps(new[] { vert, rightSafe });
            Assert.Empty(safeOverlaps);

            var (clashOverlaps, total) = DimensionTextOverlapDetector.DetectOverlaps(new[] { vert, leftClash });
            Assert.Equal(1, total);
            Assert.Single(clashOverlaps);
        }

        [Fact]
        public void OverlapDetector_Perpendicular_Crossing_WitnessLines_Without_Label_Overlap_Has_Zero_False_Positives()
        {
            // Perpendicular dim lines intersecting near (1000, 1000), but text labels sit far apart.
            var labels = new List<DimensionLabelBoxInput>
            {
                new DimensionLabelBoxInput
                {
                    DimensionId = 3001,
                    SegmentIndex = 0,
                    ValueString = "1200",
                    TextPositionUvMm = new UvPointMm(2500, 1000),
                    EstimatedTextWidthMm = 585,
                    TextHeightModelMm = 250,
                    LineDirU = 1,
                    LineDirV = 0
                },
                new DimensionLabelBoxInput
                {
                    DimensionId = 3002,
                    SegmentIndex = 0,
                    ValueString = "2400",
                    TextPositionUvMm = new UvPointMm(1000, 3000),
                    EstimatedTextWidthMm = 585,
                    TextHeightModelMm = 250,
                    LineDirU = 0,
                    LineDirV = 1
                }
            };

            var (overlaps, total) = DimensionTextOverlapDetector.DetectOverlaps(labels);
            Assert.Equal(0, total);
            Assert.Empty(overlaps);
        }

        [Fact]
        public void OverlapDetector_Flags_SameDimension_Collisions_And_Ignores_Grazing()
        {
            var labels = new List<DimensionLabelBoxInput>
            {
                new DimensionLabelBoxInput
                {
                    DimensionId = 4001,
                    SegmentIndex = 0,
                    ValueString = "100",
                    TextPositionUvMm = new UvPointMm(1000, 0),
                    EstimatedTextWidthMm = 440,
                    TextHeightModelMm = 250
                },
                new DimensionLabelBoxInput
                {
                    DimensionId = 4001,
                    SegmentIndex = 1,
                    ValueString = "120",
                    TextPositionUvMm = new UvPointMm(1150, 0),
                    EstimatedTextWidthMm = 440,
                    TextHeightModelMm = 250
                },
                // Grazing segment: only 5 mm overlap (< 0.05 * 250 = 12.5 mm) -> ignored.
                new DimensionLabelBoxInput
                {
                    DimensionId = 4002,
                    SegmentIndex = 0,
                    ValueString = "500",
                    TextPositionUvMm = new UvPointMm(1585, 0),
                    EstimatedTextWidthMm = 440,
                    TextHeightModelMm = 250
                }
            };

            var (overlaps, total) = DimensionTextOverlapDetector.DetectOverlaps(labels);
            Assert.Equal(1, total);
            var ov = Assert.Single(overlaps);
            Assert.True(ov.IsSameDimension);
            Assert.Equal(4001, ov.DimensionIdA);
            Assert.Equal(4001, ov.DimensionIdB);
        }

        [Fact]
        public void OverlapDetector_Respects_FocusFilter_SortOrder_MaxLimit_And_Scale()
        {
            // Scale 1:20 -> H = 50 mm, W = 120 mm. Pair (1,2) overlaps by 100 mm; pair (3,4) by 30 mm; pair (5,6) not in focus.
            var labels = new List<DimensionLabelBoxInput>
            {
                new DimensionLabelBoxInput { DimensionId = 1, SegmentIndex = 0, ValueString = "100", TextPositionUvMm = new UvPointMm(500, 500), EstimatedTextWidthMm = 120, TextHeightModelMm = 50 },
                new DimensionLabelBoxInput { DimensionId = 2, SegmentIndex = 0, ValueString = "100", TextPositionUvMm = new UvPointMm(520, 500), EstimatedTextWidthMm = 120, TextHeightModelMm = 50 },
                new DimensionLabelBoxInput { DimensionId = 1, SegmentIndex = 1, ValueString = "200", TextPositionUvMm = new UvPointMm(2000, 500), EstimatedTextWidthMm = 120, TextHeightModelMm = 50 },
                new DimensionLabelBoxInput { DimensionId = 3, SegmentIndex = 0, ValueString = "200", TextPositionUvMm = new UvPointMm(2090, 500), EstimatedTextWidthMm = 120, TextHeightModelMm = 50 },
                new DimensionLabelBoxInput { DimensionId = 5, SegmentIndex = 0, ValueString = "300", TextPositionUvMm = new UvPointMm(5000, 500), EstimatedTextWidthMm = 120, TextHeightModelMm = 50 },
                new DimensionLabelBoxInput { DimensionId = 6, SegmentIndex = 0, ValueString = "300", TextPositionUvMm = new UvPointMm(5010, 500), EstimatedTextWidthMm = 120, TextHeightModelMm = 50 }
            };

            var focus = new HashSet<long> { 1 };
            var (overlaps, total) = DimensionTextOverlapDetector.DetectOverlaps(labels, focusDimensionIds: focus, maxOverlaps: 1);
            Assert.Equal(2, total); // both (1,2) and (1,3), excluding (5,6)
            var top = Assert.Single(overlaps);
            Assert.Equal(2, top.DimensionIdB);
            Assert.Equal(50.0, top.OverlapDepthMm); // limited by H = 50 mm on perp axis (sat min between 100 along and 50 perp)
        }

        [Fact]
        public void Enriched_Inspect_And_Level_Witness_Roundtrip()
        {
            var req = new ManageDimensionsRequest
            {
                Action = "inspect",
                ViewId = 2826816,
                IncludeUnusedDimensionTypes = true,
                IncludeDatums = false,
                IncludeLinks = false
            };

            var dReq = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(req, CamelOpts), CamelOpts);
            Assert.NotNull(dReq);
            Assert.True(dReq!.IncludeUnusedDimensionTypes);
            Assert.False(dReq.IncludeDatums);
            Assert.False(dReq.IncludeLinks);

            var levelWitness = new DimensionWitnessSpec
            {
                Source = "level",
                ElementId = 311,
                LinkInstanceId = 2844499,
                Label = "+4.120"
            };
            var dWit = JsonSerializer.Deserialize<DimensionWitnessSpec>(
                JsonSerializer.Serialize(levelWitness, CamelOpts), CamelOpts);
            Assert.NotNull(dWit);
            Assert.Equal("level", dWit!.Source);
            Assert.Equal(2844499, dWit.LinkInstanceId);

            var res = new ManageDimensionsResult
            {
                Success = true,
                Action = "inspect",
                DimensionsCategoryHidden = false,
                SpotElevationsCategoryHidden = true,
                ViewTemplateName = "КЖ_Опалубка",
                ViewRangeMm = new ViewRangeInfo
                {
                    TopMm = 2300,
                    CutPlaneMm = 1200,
                    BottomMm = 0,
                    ViewDepthMm = -1000
                },
                DimensionTypes = new List<DimensionTypeInfo>
                {
                    new DimensionTypeInfo
                    {
                        Id = 115891,
                        Name = "00.Точн 3 знака (прозр)",
                        UsedInProjectCount = 148
                    }
                },
                Grids = new List<ViewDatumInfo>
                {
                    new ViewDatumInfo { Id = 10, Name = "1/1", Orientation = "vertical", CoordAxis = "U", CoordUvMm = 0 }
                },
                Levels = new List<ViewDatumInfo>
                {
                    new ViewDatumInfo { Id = 20, Name = "Этаж 2", Orientation = "horizontal", CoordAxis = "V", CoordUvMm = 4120, ElevationMm = 4120 }
                },
                ReferencePlanes = new List<ViewDatumInfo>
                {
                    new ViewDatumInfo { Id = 30, Name = "Ось шва", Orientation = "angled" }
                },
                Links = new List<ViewLinkInfo>
                {
                    new ViewLinkInfo { LinkInstanceId = 2844499, Name = "1-КЖ1.1_Верт.rvt : 3", IsLoaded = true, VisibleInView = true, OriginMm = new TransformPoint3D(0, 0, -4200) }
                }
            };

            var dRes = JsonSerializer.Deserialize<ManageDimensionsResult>(
                JsonSerializer.Serialize(res, CamelOpts), CamelOpts);
            Assert.NotNull(dRes);
            Assert.False(dRes!.DimensionsCategoryHidden);
            Assert.True(dRes.SpotElevationsCategoryHidden);
            Assert.Equal("КЖ_Опалубка", dRes.ViewTemplateName);
            Assert.Equal(1200, dRes.ViewRangeMm!.CutPlaneMm);
            Assert.Equal(148, dRes.DimensionTypes![0].UsedInProjectCount);
            Assert.Equal("U", dRes.Grids![0].CoordAxis);
            Assert.Equal(4120, dRes.Levels![0].ElevationMm);
            Assert.Equal("angled", dRes.ReferencePlanes![0].Orientation);
            Assert.True(dRes.Links![0].VisibleInView);
            Assert.Equal(-4200, dRes.Links[0].OriginMm!.Z);
        }

        [Fact]
        public void ClassifyPlaneOrientation_Handles_Vertical_Horizontal_And_Angled()
        {
            Assert.Equal(("vertical", "U"), ViewCoordinateFrame.ClassifyPlaneOrientation(1.0, 0.0));
            Assert.Equal(("vertical", "U"), ViewCoordinateFrame.ClassifyPlaneOrientation(-0.99, 0.01));
            Assert.Equal(("horizontal", "V"), ViewCoordinateFrame.ClassifyPlaneOrientation(0.0, 1.0));
            Assert.Equal(("horizontal", "V"), ViewCoordinateFrame.ClassifyPlaneOrientation(0.01, -0.99));
            Assert.Equal(("angled", (string?)null), ViewCoordinateFrame.ClassifyPlaneOrientation(0.7071, 0.7071));
        }

        [Fact]
        public void FilterDimensionTypesForInspect_Filters_Unused_With_PerGroup_Fallback()
        {
            var types = new List<DimensionTypeInfo>
            {
                new DimensionTypeInfo { Id = 1, Name = "Linear-Used", StyleType = "Linear", UsedInProjectCount = 12 },
                new DimensionTypeInfo { Id = 2, Name = "Linear-Unused", StyleType = "Linear", UsedInProjectCount = 0 },
                new DimensionTypeInfo { Id = 3, Name = "Spot-A", StyleType = "SpotElevation", UsedInProjectCount = 0 },
                new DimensionTypeInfo { Id = 4, Name = "Spot-B", StyleType = "SpotElevation", UsedInProjectCount = 0 },
                new DimensionTypeInfo { Id = 5, Name = "Spot-C", StyleType = "SpotElevation", UsedInProjectCount = 0 },
                new DimensionTypeInfo { Id = 6, Name = "Spot-D", StyleType = "SpotElevation", UsedInProjectCount = 0 },
                new DimensionTypeInfo { Id = 7, Name = "Spot-E", StyleType = "SpotElevation", UsedInProjectCount = 0 },
                new DimensionTypeInfo { Id = 8, Name = "Spot-F", StyleType = "SpotElevation", UsedInProjectCount = 0 }
            };

            // includeUnused == false: Linear keeps only the used style; SpotElevation has 0 used so falls back to top 5.
            var filtered = DimensionTextMetrics.FilterDimensionTypesForInspect(types, includeUnused: false);
            Assert.Equal(6, filtered.Count);
            Assert.Contains(filtered, t => t.Id == 1);
            Assert.DoesNotContain(filtered, t => t.Id == 2);
            Assert.Equal(5, filtered.FindAll(t => t.StyleType == "SpotElevation").Count);
            Assert.DoesNotContain(filtered, t => t.Id == 8);

            // includeUnused == true: returns all 8.
            var all = DimensionTextMetrics.FilterDimensionTypesForInspect(types, includeUnused: true);
            Assert.Equal(8, all.Count);
        }

        [Fact]
        public void AlignedDirection_AndEdgeWitness_RoundTripSerialization()
        {
            var witness = new DimensionWitnessSpec
            {
                Source = "edge",
                ElementId = 627729,
                Side = "max",
                Label = "east-corner"
            };

            var singleReq = new ManageDimensionsRequest
            {
                Action = "create_linear",
                Direction = "aligned",
                LineStartUvMm = new UvPointMm(9500, 6200),
                LineEndUvMm = new UvPointMm(22100, -3200),
                Witnesses = new List<DimensionWitnessSpec>
                {
                    new DimensionWitnessSpec { Source = "edge", ElementId = 627729, Side = "min" },
                    witness
                }
            };

            var dSingle = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(singleReq, CamelOpts), CamelOpts);
            Assert.NotNull(dSingle);
            Assert.Equal("aligned", dSingle!.Direction);
            Assert.Equal(2, dSingle.Witnesses!.Count);
            Assert.Equal("edge", dSingle.Witnesses[1].Source);
            Assert.Equal(627729, dSingle.Witnesses[1].ElementId);
            Assert.Equal("max", dSingle.Witnesses[1].Side);
            Assert.Equal("east-corner", dSingle.Witnesses[1].Label);

            var batchReq = new ManageDimensionsRequest
            {
                Action = "create_linear_batch",
                Items = new List<LinearDimensionBatchItemSpec>
                {
                    new LinearDimensionBatchItemSpec
                    {
                        Label = "angled-facade",
                        Direction = "aligned",
                        LineStartMm = new TransformPoint3D(9500, 6200, 0),
                        LineEndMm = new TransformPoint3D(22100, -3200, 0),
                        Witnesses = new List<DimensionWitnessSpec>
                        {
                            new DimensionWitnessSpec { Source = "edge", ElementId = 627729, Side = "min" },
                            witness
                        }
                    }
                }
            };

            var dBatch = JsonSerializer.Deserialize<ManageDimensionsRequest>(
                JsonSerializer.Serialize(batchReq, CamelOpts), CamelOpts);
            Assert.NotNull(dBatch);
            Assert.Single(dBatch!.Items!);
            Assert.Equal("aligned", dBatch.Items![0].Direction);
            Assert.Equal("edge", dBatch.Items[0].Witnesses![1].Source);
            Assert.Equal(627729, dBatch.Items[0].Witnesses![1].ElementId);
            Assert.Equal("max", dBatch.Items[0].Witnesses![1].Side);
        }

        [Fact]
        public void ManageDimensionsTool_SchemaAdvertisesAlignedDirectionAndEdgeWitness()
        {
            var registry = McpToolRegistry.CreateDefault();
            JsonObject? schema = registry.GetToolSchema("manage_dimensions");
            Assert.NotNull(schema);

            JsonObject props = schema!["inputSchema"]!["properties"]!.AsObject();

            string[] topDirs = props["direction"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToArray();
            Assert.Contains("horizontal", topDirs);
            Assert.Contains("vertical", topDirs);
            Assert.Contains("aligned", topDirs);

            string[] itemDirs = props["items"]!["items"]!["properties"]!["direction"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToArray();
            Assert.Contains("aligned", itemDirs);

            string[] witnessSources = props["witnesses"]!["items"]!["properties"]!["source"]!["enum"]!.AsArray()
                .Select(n => n!.GetValue<string>())
                .ToArray();
            Assert.Contains("edge", witnessSources);
        }
    }
}
