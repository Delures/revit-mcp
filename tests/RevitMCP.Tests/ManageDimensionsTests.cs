using System;
using System.Collections.Generic;
using System.Text.Json;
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
    }
}
