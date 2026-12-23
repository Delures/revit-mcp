using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Cli;
using RevitMCP.Cli.Mcp;
using Xunit;

namespace RevitMCP.Tests
{
    public class CliToolRunnerTests
    {
        [Fact]
        public async Task ToolsList_PrintsRegisteredTools_AndSupportsJson()
        {
            var runner = new CliToolRunner();
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await runner.RunAsync(new[] { "tools", "--json" }, stdout, stderr, TextReader.Null, CancellationToken.None);

            Assert.Equal(0, code);
            Assert.Empty(stderr.ToString());
            var arr = JsonNode.Parse(stdout.ToString()) as JsonArray;
            Assert.NotNull(arr);
            Assert.True(arr!.Count >= 30);
        }

        [Fact]
        public async Task ToolHelp_SupportsKebabCaseAlias()
        {
            var runner = new CliToolRunner();
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await runner.RunAsync(new[] { "query-elements", "--help" }, stdout, stderr, TextReader.Null, CancellationToken.None);

            Assert.Equal(0, code);
            string text = stdout.ToString();
            Assert.Contains("query_elements", text);
            Assert.Contains("Parameters:", text);
            Assert.Contains("--category", text);
        }

        [Fact]
        public void TryParseToolArguments_ConvertsSchemaTypes_AndMergesJson()
        {
            var registry = McpToolRegistry.CreateDefault(new McpJobManager());
            JsonObject? schema = registry.GetToolSchema("sync_db");
            Assert.NotNull(schema);

            string[] cliArgs =
            {
                "--json", "{\"activeViewOnly\":true}",
                "--categories", "Walls,Doors",
                "--include-params", "false",
                "--force-full"
            };

            bool ok = CliToolRunner.TryParseToolArguments(
                cliArgs,
                schema,
                TextReader.Null,
                out JsonObject parsed,
                out bool rawOutput,
                out string? error);

            Assert.True(ok, error);
            Assert.False(rawOutput);
            Assert.True(parsed["activeViewOnly"]?.GetValue<bool>());
            Assert.False(parsed["includeParams"]?.GetValue<bool>());
            Assert.True(parsed["forceFull"]?.GetValue<bool>());
            var cats = parsed["categories"] as JsonArray;
            Assert.NotNull(cats);
            Assert.Equal(2, cats!.Count);
            Assert.Equal("Walls", cats[0]?.GetValue<string>());
            Assert.Equal("Doors", cats[1]?.GetValue<string>());
        }

        [Fact]
        public void TryParseToolArguments_ReadsStdinJson()
        {
            using var stdin = new StringReader("{\"query\":\"SELECT 1\"}");
            bool ok = CliToolRunner.TryParseToolArguments(
                new[] { "--json", "-", "--raw" },
                null,
                stdin,
                out JsonObject parsed,
                out bool rawOutput,
                out string? error);

            Assert.True(ok, error);
            Assert.True(rawOutput);
            Assert.Equal("SELECT 1", parsed["query"]?.GetValue<string>());
        }

        [Fact]
        public async Task UnknownTool_ReturnsNonZeroExitCode()
        {
            var runner = new CliToolRunner();
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();

            int code = await runner.RunAsync(new[] { "nonexistent_tool_xyz" }, stdout, stderr, TextReader.Null, CancellationToken.None);

            Assert.Equal(1, code);
            Assert.Contains("Unknown tool", stderr.ToString());
        }
    }
}
