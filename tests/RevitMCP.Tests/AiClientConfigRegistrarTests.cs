using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using RevitMCP.Shared.Setup;
using Xunit;

namespace RevitMCP.Tests
{
    public class AiClientConfigRegistrarTests : IDisposable
    {
        private readonly string _tempRoot;
        private readonly AiClientEnvironment _env;
        private readonly AiClientConfigRegistrar _registrar;
        private readonly string _fakeCliPath = @"C:\Users\Test\AppData\Local\RevitMCP\bin\cli\RevitMCP.Cli.exe";

        public AiClientConfigRegistrarTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_AiSetupTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
            _env = new AiClientEnvironment
            {
                UserProfile = Path.Combine(_tempRoot, "UserProfile"),
                AppData = Path.Combine(_tempRoot, "AppData"),
                LocalAppData = Path.Combine(_tempRoot, "LocalAppData")
            };
            Directory.CreateDirectory(_env.UserProfile);
            Directory.CreateDirectory(_env.AppData);
            Directory.CreateDirectory(_env.LocalAppData);
            _registrar = new AiClientConfigRegistrar(_env);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch { }
        }

        [Fact]
        public void SupportedClients_ContainsAllTenExpectedApps()
        {
            var clients = _registrar.GetSupportedClients();
            Assert.Equal(10, clients.Count);
            string[] expectedIds =
            {
                "claude-desktop", "claude-code", "cursor", "antigravity",
                "windsurf", "gemini-cli", "vscode", "opencode", "codex", "dsh"
            };
            foreach (string id in expectedIds)
            {
                Assert.Contains(clients, c => c.Id == id);
            }
        }

        [Fact]
        public void McpServersJson_ConnectAndDisconnect_PreservesOtherServersAndCreatesBackup()
        {
            string cursorDir = Path.Combine(_env.UserProfile, ".cursor");
            Directory.CreateDirectory(cursorDir);
            string configPath = Path.Combine(cursorDir, "mcp.json");
            File.WriteAllText(configPath, "{\n  \"mcpServers\": {\n    \"other\": { \"command\": \"other.exe\", \"args\": [] }\n  }\n}\n", new UTF8Encoding(false));

            var cursor = _registrar.GetSupportedClients().Single(c => c.Id == "cursor");
            Assert.Equal(AiClientStatus.NotConnected, _registrar.Detect(cursor).Status);

            var connectRes = _registrar.Connect(cursor, _fakeCliPath);
            Assert.True(connectRes.Success, connectRes.ErrorMessage);
            Assert.True(File.Exists(connectRes.BackupPath));
            Assert.Equal(AiClientStatus.Connected, _registrar.Detect(cursor).Status);

            var json = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            var servers = json?["mcpServers"] as JsonObject;
            Assert.NotNull(servers?["other"]);
            Assert.Equal(_fakeCliPath, servers?["Revit-MCP"]?["command"]?.GetValue<string>());

            var disconnectRes = _registrar.Disconnect(cursor);
            Assert.True(disconnectRes.Success, disconnectRes.ErrorMessage);
            Assert.Equal(AiClientStatus.NotConnected, _registrar.Detect(cursor).Status);

            var afterDisconnect = JsonNode.Parse(File.ReadAllText(configPath)) as JsonObject;
            Assert.NotNull(afterDisconnect?["mcpServers"]?["other"]);
            Assert.Null(afterDisconnect?["mcpServers"]?["Revit-MCP"]);
        }

        [Fact]
        public void VsCodeAndOpenCode_UseClientSpecificSchemas()
        {
            var vscode = _registrar.GetSupportedClients().Single(c => c.Id == "vscode");
            var vsRes = _registrar.Connect(vscode, _fakeCliPath);
            Assert.True(vsRes.Success, vsRes.ErrorMessage);
            Assert.Equal(AiClientStatus.Connected, _registrar.Detect(vscode).Status);

            var vsJson = JsonNode.Parse(File.ReadAllText(vscode.ConfigPath)) as JsonObject;
            Assert.Equal("stdio", vsJson?["servers"]?["Revit-MCP"]?["type"]?.GetValue<string>());

            var opencode = _registrar.GetSupportedClients().Single(c => c.Id == "opencode");
            Directory.CreateDirectory(Path.GetDirectoryName(opencode.ConfigPath)!);
            File.WriteAllText(opencode.ConfigPath, "{\"mcp\":{\"servers\":{\"other\":{\"type\":\"local\",\"command\":[\"other.exe\"]}}}}");

            var ocRes = _registrar.Connect(opencode, _fakeCliPath);
            Assert.True(ocRes.Success, ocRes.ErrorMessage);
            Assert.Equal(AiClientStatus.Connected, _registrar.Detect(opencode).Status);

            var ocJson = JsonNode.Parse(File.ReadAllText(opencode.ConfigPath)) as JsonObject;
            var ocEntry = ocJson?["mcp"]?["servers"]?["Revit-MCP"] as JsonObject;
            Assert.Equal("local", ocEntry?["type"]?.GetValue<string>());
            Assert.Equal(_fakeCliPath.Replace('\\', '/'), (ocEntry?["command"] as JsonArray)?[0]?.GetValue<string>());
        }

        [Fact]
        public void CodexToml_ConnectAndDisconnect_PreservesOtherSections()
        {
            var codex = _registrar.GetSupportedClients().Single(c => c.Id == "codex");
            Directory.CreateDirectory(Path.GetDirectoryName(codex.ConfigPath)!);
            File.WriteAllText(codex.ConfigPath, "model = \"gpt-5\"\n\n[mcp_servers.other]\ncommand = \"other.exe\"\n");

            Assert.Equal(AiClientStatus.NotConnected, _registrar.Detect(codex).Status);

            var res = _registrar.Connect(codex, _fakeCliPath);
            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(AiClientStatus.Connected, _registrar.Detect(codex).Status);
            string afterConnect = File.ReadAllText(codex.ConfigPath);
            Assert.Contains("[mcp_servers.other]", afterConnect);
            Assert.Contains("RevitMCP.Cli.exe", afterConnect);

            var disc = _registrar.Disconnect(codex);
            Assert.True(disc.Success, disc.ErrorMessage);
            Assert.Equal(AiClientStatus.NotConnected, _registrar.Detect(codex).Status);
            string afterDisc = File.ReadAllText(codex.ConfigPath);
            Assert.Contains("[mcp_servers.other]", afterDisc);
            Assert.DoesNotContain("RevitMCP.Cli.exe", afterDisc);
        }

        [Fact]
        public void DshCordisYaml_ConnectAndDisconnect_PreservesExistingServers()
        {
            var dsh = _registrar.GetSupportedClients().Single(c => c.Id == "dsh");
            Directory.CreateDirectory(Path.GetDirectoryName(dsh.ConfigPath)!);
            File.WriteAllText(
                dsh.ConfigPath,
                "- id: mcp-manager\n" +
                "  name: \"@deepseek-ai/dsh-mcp-manager\"\n" +
                "  config:\n" +
                "    servers:\n" +
                "      other:\n" +
                "        transport: stdio\n" +
                "        command: C:\\other.exe\n" +
                "- id: snapcompact-settings\n" +
                "  name: dsh-snapcompact/settings\n");

            Assert.Equal(AiClientStatus.NotConnected, _registrar.Detect(dsh).Status);

            var res = _registrar.Connect(dsh, _fakeCliPath);
            Assert.True(res.Success, res.ErrorMessage);
            Assert.Equal(AiClientStatus.Connected, _registrar.Detect(dsh).Status);
            string afterConnect = File.ReadAllText(dsh.ConfigPath);
            Assert.Contains("other:", afterConnect);
            Assert.Contains("snapcompact-settings", afterConnect);
            Assert.Contains(_fakeCliPath, afterConnect);

            var disc = _registrar.Disconnect(dsh);
            Assert.True(disc.Success, disc.ErrorMessage);
            Assert.Equal(AiClientStatus.NotConnected, _registrar.Detect(dsh).Status);
            string afterDisc = File.ReadAllText(dsh.ConfigPath);
            Assert.Contains("other:", afterDisc);
            Assert.Contains("snapcompact-settings", afterDisc);
            Assert.DoesNotContain(_fakeCliPath, afterDisc);
        }
    }
}
