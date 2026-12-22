using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Cli.Scripting;
using RevitMCP.Shared;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;
using Xunit;

namespace RevitMCP.Tests
{
    public class ScriptFileExecutionTests
    {
        private sealed class DummyScriptContext : IScriptExecutionContext
        {
            private readonly List<string> _logs = new();
            public void Print(object? message) => _logs.Add(message?.ToString() ?? string.Empty);
            public void Log(object? message) => Print(message);
            public IReadOnlyList<string> GetLogs() => _logs;
            public void AddAffectedElements(IEnumerable<long> elementIds) { }
            public IReadOnlyList<long> GetAffectedElementIds() => Array.Empty<long>();
            public void AddWarning(WarningRecord warning) { }
            public IReadOnlyList<WarningRecord> GetWarnings() => Array.Empty<WarningRecord>();
            public void AddCapturedDialog(CapturedDialogRecord dialog) { }
            public IReadOnlyList<CapturedDialogRecord> GetCapturedDialogs() => Array.Empty<CapturedDialogRecord>();
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "revitmcp-script-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static McpToolContext CreateToolContext(string tempDir)
        {
            return new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(Path.Combine(tempDir, "knowledge")),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase },
                new ScriptScratchStore(Path.Combine(tempDir, "scripts")));
        }

        private static string ExtractToolText(JsonRpcResponse response)
        {
            object result = response.Result ?? throw new InvalidOperationException("Response has no result.");
            var node = JsonNode.Parse(JsonSerializer.Serialize(result, result.GetType()))!;
            return node["content"]![0]!["text"]!.GetValue<string>();
        }

        private static bool ExtractIsError(JsonRpcResponse response)
        {
            object result = response.Result ?? throw new InvalidOperationException("Response has no result.");
            var node = JsonNode.Parse(JsonSerializer.Serialize(result, result.GetType()))!;
            return node["isError"]!.GetValue<bool>();
        }

        [Fact]
        public void ScriptScratchStore_SavesInlineScriptAndCleansExpiredAndExcessFiles()
        {
            string tempDir = CreateTempDir();
            try
            {
                string scriptsDir = Path.Combine(tempDir, "scripts");
                var store = new ScriptScratchStore(scriptsDir, maxAge: TimeSpan.FromDays(7), maxFiles: 3);

                DateTime now = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
                string savedPath = store.SaveInlineScript("return 42;", "Count Walls / Levels", now);

                Assert.True(File.Exists(savedPath));
                Assert.StartsWith(scriptsDir, savedPath, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("count-walls-levels", Path.GetFileName(savedPath), StringComparison.Ordinal);
                Assert.Equal("return 42;", File.ReadAllText(savedPath, Encoding.UTF8));

                // Create an expired script, 3 fresh scripts, a non-script file, and a nested folder.
                string expiredPath = Path.Combine(scriptsDir, "expired.cs");
                File.WriteAllText(expiredPath, "return 0;");
                File.SetLastWriteTimeUtc(expiredPath, now.AddDays(-10));

                string keepNotePath = Path.Combine(scriptsDir, "readme.txt");
                File.WriteAllText(keepNotePath, "not a script");
                File.SetLastWriteTimeUtc(keepNotePath, now.AddDays(-30));

                string subDir = Path.Combine(scriptsDir, "nested");
                Directory.CreateDirectory(subDir);
                string nestedScript = Path.Combine(subDir, "keep.cs");
                File.WriteAllText(nestedScript, "return 1;");
                File.SetLastWriteTimeUtc(nestedScript, now.AddDays(-30));

                string f1 = Path.Combine(scriptsDir, "fresh1.cs");
                string f2 = Path.Combine(scriptsDir, "fresh2.cs");
                string f3 = Path.Combine(scriptsDir, "fresh3.cs");
                File.WriteAllText(f1, "return 1;");
                File.WriteAllText(f2, "return 2;");
                File.WriteAllText(f3, "return 3;");
                File.SetLastWriteTimeUtc(savedPath, now.AddMinutes(-40));
                File.SetLastWriteTimeUtc(f1, now.AddMinutes(-30));
                File.SetLastWriteTimeUtc(f2, now.AddMinutes(-20));
                File.SetLastWriteTimeUtc(f3, now.AddMinutes(-10));

                int deleted = store.Cleanup(utcNow: now);

                Assert.Equal(2, deleted); // expired.cs + oldest fresh (savedPath)
                Assert.False(File.Exists(expiredPath));
                Assert.False(File.Exists(savedPath));
                Assert.True(File.Exists(f1));
                Assert.True(File.Exists(f2));
                Assert.True(File.Exists(f3));
                Assert.True(File.Exists(keepNotePath));
                Assert.True(File.Exists(nestedScript));
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public async Task ExecuteCSharpTool_ValidatesMutuallyExclusiveCodeAndScriptPath()
        {
            string tempDir = CreateTempDir();
            try
            {
                var tool = new ExecuteCSharpTool();
                var schema = JsonSerializer.SerializeToNode(tool.InputSchema)!.AsObject();
                var props = schema["properties"]!.AsObject();
                Assert.NotNull(props["code"]);
                Assert.NotNull(props["scriptPath"]);
                var required = schema["required"]?.AsArray().Select(n => n!.GetValue<string>()).ToArray() ?? Array.Empty<string>();
                Assert.DoesNotContain("code", required);
                Assert.DoesNotContain("scriptPath", required);

                var context = CreateToolContext(tempDir);

                var neitherResp = await tool.ExecuteAsync(context, 1, new JsonObject(), CancellationToken.None);
                Assert.True(ExtractIsError(neitherResp));
                Assert.Contains("Either 'code' or 'scriptPath'", ExtractToolText(neitherResp), StringComparison.Ordinal);

                var bothArgs = new JsonObject
                {
                    ["code"] = "return 1;",
                    ["scriptPath"] = Path.Combine(tempDir, "a.cs")
                };
                var bothResp = await tool.ExecuteAsync(context, 2, bothArgs, CancellationToken.None);
                Assert.True(ExtractIsError(bothResp));
                Assert.Contains("not both", ExtractToolText(bothResp), StringComparison.Ordinal);

                var missingArgs = new JsonObject
                {
                    ["scriptPath"] = Path.Combine(tempDir, "does-not-exist.cs")
                };
                var missingResp = await tool.ExecuteAsync(context, 3, missingArgs, CancellationToken.None);
                Assert.True(ExtractIsError(missingResp));
                Assert.Contains("not found", ExtractToolText(missingResp), StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        [Fact]
        public void RoslynScriptEngine_MapsCompilationAndRuntimeLinesToSourceFile()
        {
            var engine = new RoslynScriptEngine();
            var ctx = new DummyScriptContext();
            string fakePath = @"C:\Temp\RevitMCP\scripts\demo_script.cs";

            // Line 1: using directive; Line 2: blank; Line 3: valid; Line 4: undefined symbol
            string badCode = string.Join("\n", new[]
            {
                "using System.Text.RegularExpressions;",
                "",
                "int a = 1;",
                "return unknownVariable + a;"
            });

            ExecuteScriptResult compileFail = engine.Execute(badCode, ctx, null, fakePath);
            Assert.False(compileFail.Success);
            Assert.Equal("SCRIPT_COMPILATION_ERROR", compileFail.ErrorCode);
            Assert.Equal(fakePath, compileFail.ScriptPath);
            Assert.Contains("demo_script.cs:line 4", compileFail.ErrorMessage, StringComparison.Ordinal);

            // Runtime exception on line 4
            string runtimeFailCode = string.Join("\n", new[]
            {
                "using System.Text.RegularExpressions;",
                "",
                "int x = 1;",
                "throw new InvalidOperationException(\"boom \" + x);"
            });

            ExecuteScriptResult runtimeFail = engine.Execute(runtimeFailCode, ctx, null, fakePath);
            Assert.False(runtimeFail.Success);
            Assert.Equal("SCRIPT_EXECUTION_ERROR", runtimeFail.ErrorCode);
            Assert.Equal(fakePath, runtimeFail.ScriptPath);
            Assert.Contains("demo_script.cs:line 4", runtimeFail.ErrorMessage, StringComparison.Ordinal);

            // Success preserves ScriptPath
            ExecuteScriptResult ok = engine.Execute("return 123;", ctx, null, fakePath);
            Assert.True(ok.Success);
            Assert.Equal(123, ok.ReturnValue);
            Assert.Equal(fakePath, ok.ScriptPath);
        }

        [Fact]
        public void ServerInstructions_DocumentScriptPathWorkflow()
        {
            string instructions = McpServer.BuildInstructions(McpToolProfile.Code);
            Assert.Contains("scriptPath", instructions, StringComparison.Ordinal);
            Assert.Contains(@"%TEMP%\RevitMCP\scripts", instructions, StringComparison.Ordinal);
        }
    }
}
