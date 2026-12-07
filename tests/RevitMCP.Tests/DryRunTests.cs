using System.Collections.Generic;
using System.Text.Json;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class DryRunTests
    {
        [Fact]
        public void Request_Deserializes_DryRun()
        {
            const string json = @"{ ""code"": ""return null;"", ""dryRun"": true }";

            var request = JsonSerializer.Deserialize<ExecuteScriptRequest>(json);

            Assert.NotNull(request);
            Assert.True(request!.DryRun);
        }

        [Fact]
        public void Request_DryRun_Defaults_To_False()
        {
            var request = JsonSerializer.Deserialize<ExecuteScriptRequest>(@"{ ""code"": ""return null;"" }");

            Assert.NotNull(request);
            Assert.False(request!.DryRun);
        }

        [Fact]
        public void Result_Serializes_The_Dry_Run_Report()
        {
            var result = new ExecuteScriptResult
            {
                Success = true,
                DryRun = true,
                RolledBack = true,
                Changes = new List<ScriptChangeRecord>
                {
                    new ScriptChangeRecord
                    {
                        ElementId = 42,
                        Change = "added",
                        ElementClass = "Extrusion",
                        Name = "Тело",
                        Category = "Формы"
                    },
                    new ScriptChangeRecord
                    {
                        ElementId = 7,
                        Change = "deleted"
                    }
                },
                ChangesTruncated = 3,
                Measurements = new List<ScriptMeasurement>
                {
                    new ScriptMeasurement
                    {
                        Key = "formVolume",
                        Unit = "m3",
                        Before = 0.124,
                        After = 0.131,
                        Delta = 0.007,
                        Changed = true
                    },
                    new ScriptMeasurement
                    {
                        Key = "parameter:Ширина",
                        BeforeText = "1000",
                        AfterText = "1200",
                        Changed = true
                    }
                }
            };

            string json = JsonSerializer.Serialize(result);

            Assert.Contains("\"dryRun\":true", json);
            Assert.Contains("\"rolledBack\":true", json);
            Assert.Contains("\"changes\"", json);
            Assert.Contains("\"changesTruncated\":3", json);
            Assert.Contains("\"measurements\"", json);
            Assert.Contains("\"elementId\":42", json);
            Assert.Contains("\"change\":\"added\"", json);
            Assert.Contains("\"key\":\"formVolume\"", json);
            Assert.Contains("\"beforeText\":\"1000\"", json);
            Assert.Contains("\"afterText\":\"1200\"", json);
        }

        [Fact]
        public void Result_Omits_Dry_Run_Fields_For_A_Normal_Call()
        {
            var result = new ExecuteScriptResult { Success = true };

            string json = JsonSerializer.Serialize(result);

            Assert.DoesNotContain("\"dryRun\"", json);
            Assert.DoesNotContain("\"rolledBack\"", json);
            Assert.DoesNotContain("\"changes\"", json);
            Assert.DoesNotContain("\"measurements\"", json);
        }

        [Fact]
        public void Dry_Run_Report_Round_Trips()
        {
            var result = new ExecuteScriptResult
            {
                Success = true,
                DryRun = true,
                RolledBack = true,
                Changes = new List<ScriptChangeRecord>
                {
                    new ScriptChangeRecord { ElementId = 1, Change = "modified", Name = "Стержень" }
                },
                Measurements = new List<ScriptMeasurement>
                {
                    new ScriptMeasurement
                    {
                        Key = "pathLength",
                        Unit = "mm",
                        Before = 20567.9,
                        After = 17300.0,
                        Delta = -3267.9,
                        Changed = true
                    }
                }
            };

            string json = JsonSerializer.Serialize(result);
            var restored = JsonSerializer.Deserialize<ExecuteScriptResult>(json);

            Assert.NotNull(restored);
            Assert.True(restored!.DryRun);
            Assert.True(restored.RolledBack);
            Assert.Single(restored.Changes!);
            Assert.Equal("modified", restored.Changes![0].Change);
            Assert.Single(restored.Measurements!);
            Assert.Equal("pathLength", restored.Measurements![0].Key);
            Assert.Equal(-3267.9, restored.Measurements![0].Delta!.Value, 3);
        }

        [Fact]
        public void ExecuteCSharp_Tool_Schema_Exposes_DryRun()
        {
            var tool = new ExecuteCSharpTool();

            string schema = JsonSerializer.Serialize(tool.InputSchema);

            Assert.Contains("\"dryRun\"", schema);
            Assert.Contains("\"boolean\"", schema);
        }
    }
}
