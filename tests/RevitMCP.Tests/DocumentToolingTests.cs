using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using Xunit;

namespace RevitMCP.Tests
{
    public class DocumentToolingTests
    {
        private static JsonObject SchemaOf(object inputSchema) =>
            JsonSerializer.SerializeToNode(inputSchema)!.AsObject();

        private static JsonNode ResultPayload(JsonRpcResponse response)
        {
            object result = response.Result ?? throw new InvalidOperationException("Response has no result.");
            return JsonNode.Parse(JsonSerializer.Serialize(result, result.GetType()))!;
        }

        private static McpToolContext CreateContext()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-tests-" + Guid.NewGuid().ToString("N"));
            return new McpToolContext(
                new RevitSessionRouter(),
                new AgentKnowledgeManager(tempDir),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }

        [Fact]
        public void ManageDocumentsSchema_ExposesActivateAndTargeting()
        {
            var tool = new ManageDocumentsTool();
            var schema = SchemaOf(tool.InputSchema);

            var actions = schema["properties"]!["action"]!["enum"]!.AsArray()
                .Select(node => node!.GetValue<string>())
                .ToArray();

            Assert.Contains("activate", actions);
            Assert.Contains("new_project", actions);
            Assert.Contains("new_family", actions);
            Assert.NotNull(schema["properties"]!["documentTitle"]);
            Assert.NotNull(schema["properties"]!["activate"]);
            Assert.NotNull(schema["properties"]!["templatePath"]);
            Assert.NotNull(schema["properties"]!["savePath"]);
            Assert.NotNull(schema["properties"]!["units"]);
            Assert.Contains("activate", tool.Description);
            Assert.Contains("new_project", tool.Description);
        }

        [Fact]
        public void ManageDocumentsRequest_DeserializesTargetAndActivate()
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var request = JsonSerializer.Deserialize<ManageDocumentsRequest>(
                "{\"action\":\"open\",\"activate\":false,\"documentTitle\":\"Family1\"}", options);

            Assert.NotNull(request);
            Assert.False(request!.Activate);
            Assert.Equal("Family1", request.DocumentTitle);
        }

        [Fact]
        public void ManageDocumentsRequest_DeserializesNewProjectFields()
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var request = JsonSerializer.Deserialize<ManageDocumentsRequest>(
                "{\"action\":\"new_project\",\"templatePath\":\"C:\\\\t\\\\m.rte\",\"savePath\":\"C:\\\\out\\\\a.rvt\",\"units\":\"imperial\",\"activate\":false}",
                options);

            Assert.NotNull(request);
            Assert.Equal("new_project", request!.Action);
            Assert.Equal("C:\\t\\m.rte", request.TemplatePath);
            Assert.Equal("C:\\out\\a.rvt", request.SavePath);
            Assert.Equal("imperial", request.Units);
            Assert.False(request.Activate);
        }

        [Fact]
        public void ManageDocumentsResult_SerializesCreatedDocument()
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var result = new ManageDocumentsResult
            {
                Success = true,
                Message = "Created",
                CreatedDocument = new DocumentInfo { Title = "Family1", PathName = "C:\\a.rfa", IsFamilyDocument = true }
            };

            var json = JsonSerializer.Serialize(result, options);
            var body = JsonNode.Parse(json)!.AsObject();

            Assert.Equal("Family1", body["createdDocument"]!["title"]!.GetValue<string>());
            Assert.True(body["createdDocument"]!["isFamilyDocument"]!.GetValue<bool>());
        }

        [Fact]
        public void Registry_InjectsProcessIdIntoRevitToolsOnly()
        {
            var registry = McpToolRegistry.CreateDefault();

            Assert.NotNull(registry.GetToolSchema("execute_csharp")!["inputSchema"]!["properties"]!["processId"]);
            Assert.NotNull(registry.GetToolSchema("family_parameters")!["inputSchema"]!["properties"]!["processId"]);

            Assert.Null(registry.GetToolSchema("list_revit_instances")!["inputSchema"]!["properties"]!["processId"]);
            Assert.Null(registry.GetToolSchema("describe_tool")!["inputSchema"]!["properties"]!["processId"]);
        }

        [Fact]
        public async Task DescribeTool_ReturnsSchemaForName()
        {
            var registry = McpToolRegistry.CreateDefault();
            Assert.True(registry.TryGetTool("describe_tool", out IMcpTool? tool));

            var response = await tool!.ExecuteAsync(
                CreateContext(),
                1,
                JsonNode.Parse("{\"name\":\"family_parameters\"}"),
                CancellationToken.None);

            var payload = ResultPayload(response);
            Assert.False(payload["isError"]!.GetValue<bool>());

            string text = payload["content"]![0]!["text"]!.GetValue<string>();
            var body = JsonNode.Parse(text)!.AsObject();

            Assert.Equal("family_parameters", body["tools"]![0]!["name"]!.GetValue<string>());
            Assert.NotNull(body["tools"]![0]!["inputSchema"]!["properties"]!["processId"]);
        }

        [Fact]
        public async Task DescribeTool_ReportsUnknownTool()
        {
            var registry = McpToolRegistry.CreateDefault();
            Assert.True(registry.TryGetTool("describe_tool", out IMcpTool? tool));

            var response = await tool!.ExecuteAsync(
                CreateContext(),
                2,
                JsonNode.Parse("{\"name\":\"missing_tool\"}"),
                CancellationToken.None);

            var payload = ResultPayload(response);
            Assert.True(payload["isError"]!.GetValue<bool>());

            string text = payload["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("Unknown tool", text);
            Assert.Contains("missing_tool", text);
        }

        [Fact]
        public void UseInstance_RejectsNonPositiveProcessId()
        {
            var router = new RevitSessionRouter();

            Assert.Throws<ArgumentOutOfRangeException>(() => router.UseInstance(0));
            Assert.Throws<ArgumentOutOfRangeException>(() => router.UseInstance(-1));
        }

        [Fact]
        public void ManageDocumentsSchema_ExposesWorksharingOptions()
        {
            var tool = new ManageDocumentsTool();
            var schema = SchemaOf(tool.InputSchema);
            var props = schema["properties"]!.AsObject();

            Assert.NotNull(props["createLocal"]);
            Assert.NotNull(props["localPath"]);
            Assert.NotNull(props["allowDirectCentralOpen"]);
            Assert.Contains("createLocal", tool.Description, StringComparison.Ordinal);
            Assert.Contains("sync_with_central", tool.Description, StringComparison.Ordinal);
        }

        [Fact]
        public void ManageDocumentsRequestAndResult_SerializeWorksharingFields()
        {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var request = JsonSerializer.Deserialize<ManageDocumentsRequest>(
                "{\"action\":\"open\",\"filePath\":\"R:\\\\Central\\\\M.rvt\",\"createLocal\":true,\"localPath\":\"C:\\\\Local\\\\M_u.rvt\",\"allowDirectCentralOpen\":false}",
                options);

            Assert.NotNull(request);
            Assert.True(request!.CreateLocal);
            Assert.Equal("C:\\Local\\M_u.rvt", request.LocalPath);
            Assert.False(request.AllowDirectCentralOpen);

            var result = new ManageDocumentsResult
            {
                Success = true,
                LocalCopyPath = "C:\\Local\\M_u.rvt",
                ActiveDocument = new DocumentInfo
                {
                    Title = "M_u",
                    PathName = "C:\\Local\\M_u.rvt",
                    IsWorkshared = true,
                    IsDetached = false,
                    WorksharingRole = "local",
                    CentralModelPath = "R:\\Central\\M.rvt"
                }
            };

            var body = JsonNode.Parse(JsonSerializer.Serialize(result, options))!.AsObject();
            Assert.Equal("C:\\Local\\M_u.rvt", body["localCopyPath"]!.GetValue<string>());
            Assert.Equal("local", body["activeDocument"]!["worksharingRole"]!.GetValue<string>());
            Assert.False(body["activeDocument"]!["isDetached"]!.GetValue<bool>());
            Assert.Equal("R:\\Central\\M.rvt", body["activeDocument"]!["centralModelPath"]!.GetValue<string>());
        }

        [Fact]
        public void ServerInstructions_DocumentWorksharingWorkflow()
        {
            string instructions = McpServer.BuildInstructions(McpToolProfile.Code);
            Assert.Contains("createLocal=true", instructions, StringComparison.Ordinal);
            Assert.Contains("sync_with_central", instructions, StringComparison.Ordinal);
            Assert.Contains("CENTRAL_MODEL_REQUIRES_MODE", instructions, StringComparison.Ordinal);
        }
    }
}
