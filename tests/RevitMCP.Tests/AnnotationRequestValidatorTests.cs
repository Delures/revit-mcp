using System.Collections.Generic;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class AnnotationRequestValidatorTests
    {
        [Fact]
        public void Null_Request_Is_Rejected()
        {
            Assert.False(AnnotationRequestValidator.TryValidate(null, out var error));
            Assert.Contains("Missing request", error);
        }

        [Fact]
        public void Unknown_Mode_Is_Rejected()
        {
            var request = new CreateAnnotationsRequest { Mode = "spot_elevation" };

            Assert.False(AnnotationRequestValidator.TryValidate(request, out var error));
            Assert.Contains("Unknown annotation mode", error);
        }

        [Fact]
        public void Dimension_With_Elements_Is_Valid()
        {
            var request = new CreateAnnotationsRequest
            {
                Mode = AnnotationModes.Dimension,
                Axis = "y",
                Side = "min",
                OffsetMm = 2200,
                ElementIds = new List<long> { 101, 102 }
            };

            Assert.True(AnnotationRequestValidator.TryValidate(request, out var error), error);
        }

        [Fact]
        public void Dimension_With_Grids_Only_Is_Valid()
        {
            var request = new CreateAnnotationsRequest
            {
                GridIds = new List<long> { 5, 6 }
            };

            Assert.True(AnnotationRequestValidator.TryValidate(request, out var error), error);
        }

        [Fact]
        public void Dimension_Without_Any_Reference_Is_Rejected()
        {
            Assert.False(AnnotationRequestValidator.TryValidate(new CreateAnnotationsRequest(), out var error));
            Assert.Contains("elementIds", error);
        }

        [Fact]
        public void Dimension_Rejects_Unknown_Axis_And_Side()
        {
            var badAxis = new CreateAnnotationsRequest { Axis = "z", ElementIds = new List<long> { 1 } };
            Assert.False(AnnotationRequestValidator.TryValidate(badAxis, out var axisError));
            Assert.Contains("axis", axisError);

            var badSide = new CreateAnnotationsRequest { Side = "middle", ElementIds = new List<long> { 1 } };
            Assert.False(AnnotationRequestValidator.TryValidate(badSide, out var sideError));
            Assert.Contains("Side", sideError);
        }

        [Fact]
        public void Dimension_Rejects_Offset_Outside_The_Sanity_Range()
        {
            var request = new CreateAnnotationsRequest
            {
                OffsetMm = 250000,
                ElementIds = new List<long> { 1 }
            };

            Assert.False(AnnotationRequestValidator.TryValidate(request, out var error));
            Assert.Contains("Offset", error);
        }

        [Fact]
        public void Dimension_Rejects_Unknown_Reference_Mode()
        {
            var request = new CreateAnnotationsRequest
            {
                ReferenceMode = "edges",
                ElementIds = new List<long> { 1 }
            };

            Assert.False(AnnotationRequestValidator.TryValidate(request, out var error));
            Assert.Contains("reference mode", error);
        }

        [Fact]
        public void Tag_Requires_Element_Ids()
        {
            Assert.False(AnnotationRequestValidator.TryValidate(new CreateAnnotationsRequest { Mode = AnnotationModes.Tag }, out var error));
            Assert.Contains("tag requires", error);

            var valid = new CreateAnnotationsRequest
            {
                Mode = AnnotationModes.Tag,
                ElementIds = new List<long> { 42 },
                AddLeader = false
            };
            Assert.True(AnnotationRequestValidator.TryValidate(valid, out var validError), validError);
        }

        [Fact]
        public void TextNote_Requires_Text_And_Position()
        {
            var noText = new CreateAnnotationsRequest
            {
                Mode = AnnotationModes.TextNote,
                Position = new TransformPoint3D { X = 0, Y = 0, Z = 0 }
            };
            Assert.False(AnnotationRequestValidator.TryValidate(noText, out var textError));
            Assert.Contains("text", textError);

            var noPosition = new CreateAnnotationsRequest
            {
                Mode = AnnotationModes.TextNote,
                Text = "Slab P-1"
            };
            Assert.False(AnnotationRequestValidator.TryValidate(noPosition, out var positionError));
            Assert.Contains("position", positionError);

            var valid = new CreateAnnotationsRequest
            {
                Mode = AnnotationModes.TextNote,
                Text = "Slab P-1",
                Position = new TransformPoint3D { X = 1000, Y = 2000, Z = 0 }
            };
            Assert.True(AnnotationRequestValidator.TryValidate(valid, out var validError), validError);
        }

        [Fact]
        public void Request_Serialization_Roundtrip_Keeps_Parameters()
        {
            var request = new CreateAnnotationsRequest
            {
                Mode = "dimension",
                Axis = "x",
                OffsetMm = 2900,
                IncludeGrids = true,
                ElementIds = new List<long> { 3522942, 3522943 },
                ReferenceMode = AnnotationReferenceModes.BothFaces
            };

            string json = System.Text.Json.JsonSerializer.Serialize(request);
            var restored = System.Text.Json.JsonSerializer.Deserialize<CreateAnnotationsRequest>(json);

            Assert.NotNull(restored);
            Assert.Equal(2900, restored!.OffsetMm);
            Assert.True(restored.IncludeGrids);
            Assert.Equal(2, restored.ElementIds.Count);
            Assert.Equal("both_faces", restored.ReferenceMode);
        }
    }
}
