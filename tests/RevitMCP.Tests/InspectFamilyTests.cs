using System.Collections.Generic;
using System.Text.Json;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    public class InspectFamilyTests
    {
        [Fact]
        public void Request_Defaults_Are_AgentFriendly()
        {
            var request = JsonSerializer.Deserialize<InspectFamilyRequest>("{}");

            Assert.NotNull(request);
            Assert.Equal(500, request!.Limit);
            Assert.Equal(0, request.Offset);
            Assert.True(request.IncludeTypeValues);
            Assert.Null(request.Sections);
        }

        [Fact]
        public void Request_Deserializes_Sections_And_Filter()
        {
            var request = JsonSerializer.Deserialize<InspectFamilyRequest>(
                "{\"sections\":[\"parameters\",\"dimensions\"],\"elementIds\":[1,2],\"limit\":10}");

            Assert.NotNull(request);
            Assert.Equal(new List<string> { "parameters", "dimensions" }, request!.Sections);
            Assert.Equal(new List<long> { 1, 2 }, request.ElementIds);
            Assert.Equal(10, request.Limit);
        }

        [Fact]
        public void Result_Uses_Stable_Json_Names_For_Reference_Semantics()
        {
            var result = new InspectFamilyResult
            {
                Document = new FamilyDocumentInfo { Title = "Test", IsFamily = true },
                Dimensions = new List<FamilyDimensionInfo>
                {
                    new FamilyDimensionInfo
                    {
                        Id = 10,
                        Shape = "Linear",
                        ValueMm = 17300,
                        LabelableHeuristic = false,
                        References = new List<FamilyDimensionReferenceInfo>
                        {
                            new FamilyDimensionReferenceInfo
                            {
                                Index = 0,
                                ElementId = 11233,
                                RefType = "NONE",
                                IsGeometric = false,
                                IsPoint = true
                            }
                        }
                    }
                }
            };

            string json = JsonSerializer.Serialize(result);

            Assert.Contains("\"document\"", json);
            Assert.Contains("\"labelableHeuristic\"", json);
            Assert.Contains("\"isGeometric\":false", json);
            Assert.Contains("\"refType\":\"NONE\"", json);
            Assert.Contains("\"valueMm\":17300", json);
        }

        [Fact]
        public void Result_Omits_Empty_Optional_Sections()
        {
            var result = new InspectFamilyResult { Success = true };
            string json = JsonSerializer.Serialize(result);

            Assert.Contains("\"success\":true", json);
            Assert.DoesNotContain("\"dimensions\"", json);
            Assert.DoesNotContain("\"parameters\"", json);
        }
    }
}
