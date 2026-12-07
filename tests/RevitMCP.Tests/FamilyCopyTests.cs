using System.Text.Json;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    public class FamilyCopyTests
    {
        [Fact]
        public void Request_Deserializes_The_Copy_Spec()
        {
            const string json = @"{
                ""action"": ""copy"",
                ""copy"": {
                    ""from"": { ""path"": ""C:\\Families\\Source.rfa"" },
                    ""matchBy"": ""name"",
                    ""include"": [""Ширина"", ""ADSK_*""],
                    ""exclude"": [""*_temp""],
                    ""includeFormulas"": false
                }
            }";

            var request = JsonSerializer.Deserialize<FamilyParametersRequest>(json);

            Assert.NotNull(request);
            Assert.Equal("copy", request!.Action);
            Assert.NotNull(request.Copy);
            Assert.Equal("C:\\Families\\Source.rfa", request.Copy!.From!.Path);
            Assert.Null(request.Copy.From.Document);
            Assert.Equal("name", request.Copy.MatchBy);
            Assert.Equal(2, request.Copy.Include!.Count);
            Assert.Single(request.Copy.Exclude!);
            Assert.False(request.Copy.IncludeFormulas);
        }

        [Fact]
        public void Include_Formulas_Defaults_To_True()
        {
            var request = JsonSerializer.Deserialize<FamilyParametersRequest>(
                @"{""action"":""copy"",""copy"":{""from"":{""document"":""Source""}}}");

            Assert.NotNull(request);
            Assert.True(request!.Copy!.IncludeFormulas);
            Assert.Equal("Source", request.Copy.From!.Document);
        }

        [Fact]
        public void Copy_Source_Accepts_Process_Id_For_An_Explicit_Error()
        {
            var source = JsonSerializer.Deserialize<FamilyCopySource>(@"{""processId"": 1234}");

            Assert.NotNull(source);
            Assert.Equal(1234, source!.ProcessId);
        }

        [Fact]
        public void Result_Serializes_The_Source()
        {
            var result = new FamilyParametersResult { Action = "copy", Source = "C:\\Families\\Source.rfa" };

            string json = JsonSerializer.Serialize(result);

            Assert.Contains("\"source\":\"C:\\\\Families\\\\Source.rfa\"", json);
        }

        [Theory]
        [InlineData("Ширина", "Ширина", true)]
        [InlineData("ширина", "Ширина", true)]
        [InlineData("Ширин*", "Ширина", true)]
        [InlineData("Ширина", "Шири", false)]
        [InlineData("*_temp", "Width_temp", true)]
        [InlineData("*_temp", "Width", false)]
        [InlineData("Ширин?", "Ширина", true)]
        [InlineData("Ширин?", "Ширина2", false)]
        [InlineData("A*B", "AxxB", true)]
        [InlineData("A*B", "AxxBC", false)]
        [InlineData("", "", true)]
        public void Wildcard_Match_Works(string pattern, string name, bool expected)
        {
            Assert.Equal(expected, FamilyParameterFilters.IsMatch(pattern, name));
        }

        [Fact]
        public void ShouldCopy_Honors_Include_And_Exclude()
        {
            Assert.True(FamilyParameterFilters.ShouldCopy("Ширина", null, null));
            Assert.True(FamilyParameterFilters.ShouldCopy("Ширина", new string[0], new[] { "ADSK_*" }));

            Assert.True(FamilyParameterFilters.ShouldCopy("Ширина", new[] { "Ширин*" }, null));
            Assert.False(FamilyParameterFilters.ShouldCopy("Высота", new[] { "Ширин*" }, null));

            // exclude wins over include
            Assert.False(FamilyParameterFilters.ShouldCopy("Ширина", new[] { "Ширин*" }, new[] { "Ширина" }));

            Assert.False(FamilyParameterFilters.ShouldCopy(null, null, null));
            Assert.False(FamilyParameterFilters.ShouldCopy("", null, null));
        }
    }
}
