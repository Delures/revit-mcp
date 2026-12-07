using System.Collections.Generic;
using System.Text.Json;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    public class FamilyParametersTests
    {
        [Fact]
        public void Request_Defaults_To_List_And_No_Dry_Run()
        {
            var request = JsonSerializer.Deserialize<FamilyParametersRequest>("{}");

            Assert.NotNull(request);
            Assert.Equal("list", request!.Action);
            Assert.False(request.DryRun);
            Assert.False(request.IncludeDataTypes);
            Assert.Null(request.OnError);
            Assert.Null(request.Items);
        }

        [Fact]
        public void Request_Deserializes_Batch_Items()
        {
            const string json = @"{
                ""action"": ""add"",
                ""onError"": ""continue"",
                ""dryRun"": true,
                ""items"": [
                    { ""name"": ""Ширина"", ""dataType"": ""Length"", ""instance"": true, ""group"": ""Geometry"", ""value"": 60, ""unit"": ""mm"" },
                    { ""name"": ""Угол"", ""dataType"": ""Angle"", ""values"": { ""Тип 1"": 45, ""Тип 2"": 90 }, ""unit"": ""deg"" },
                    { ""name"": ""Марка"", ""newName"": ""Обозначение"" },
                    { ""name"": ""Удалить"", ""force"": true }
                ]
            }";

            var request = JsonSerializer.Deserialize<FamilyParametersRequest>(json);

            Assert.NotNull(request);
            Assert.Equal("add", request!.Action);
            Assert.Equal("continue", request.OnError);
            Assert.True(request.DryRun);
            Assert.Equal(4, request.Items!.Count);

            var first = request.Items[0];
            Assert.Equal("Ширина", first.Name);
            Assert.Equal("Length", first.DataType);
            Assert.True(first.Instance);
            Assert.Equal("Geometry", first.Group);
            Assert.True(first.Value is JsonElement element && element.GetDouble() == 60);
            Assert.Equal("mm", first.Unit);

            Assert.Equal(2, request.Items[1].Values!.Count);
            Assert.Equal("Обозначение", request.Items[2].NewName);
            Assert.True(request.Items[3].Force);
        }

        [Fact]
        public void Set_Formula_Items_Carry_The_Formula_And_Its_Type()
        {
            var request = JsonSerializer.Deserialize<FamilyParametersRequest>(
                @"{""action"":""set_formula"",""items"":[{""name"":""Height"",""formula"":""Width / 2""},{""name"":""Width"",""formula"":""""}]}");

            Assert.Equal("set_formula", request!.Action);
            Assert.Equal("Width / 2", request.Items![0].Formula);
            Assert.Equal(string.Empty, request.Items[1].Formula);

            string json = JsonSerializer.Serialize(new FamilyParameterEditResult
            {
                Index = 0,
                Name = "Height",
                Status = "applied",
                Formula = "Width / 2",
                FormulaType = "Length"
            });

            Assert.Contains("\"formula\":\"Width / 2\"", json);
            Assert.Contains("\"formulaType\":\"Length\"", json);
        }

        [Fact]
        public void Result_Serializes_Statuses_And_Omits_Empty_Lists()
        {
            var result = new FamilyParametersResult
            {
                Action = "add",
                TotalApplied = 1,
                TotalFailed = 1,
                Items = new List<FamilyParameterEditResult>
                {
                    new FamilyParameterEditResult
                    {
                        Index = 0,
                        Name = "Ширина",
                        Status = "applied",
                        ParameterId = 42,
                        DataType = "Length"
                    },
                    new FamilyParameterEditResult
                    {
                        Index = 1,
                        Name = "Высота",
                        Status = "failed",
                        Message = "A family parameter named 'Высота' already exists.",
                        Warnings = new List<string> { "Parameter added, but values were not set: no type" }
                    }
                }
            };

            string json = JsonSerializer.Serialize(result);

            Assert.Contains("\"action\":\"add\"", json);
            Assert.Contains("\"status\":\"applied\"", json);
            Assert.Contains("\"parameterId\":42", json);
            Assert.Contains("\"warnings\":[\"Parameter added, but values were not set: no type\"]", json);
            Assert.DoesNotContain("\"dependencies\"", json);
            Assert.DoesNotContain("\"warnings\":null", json);
        }
    }
}
