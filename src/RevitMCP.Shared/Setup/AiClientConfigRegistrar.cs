using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RevitMCP.Shared.Setup
{
    public enum AiClientStatus
    {
        NotInstalled,
        NotConnected,
        Connected
    }

    public enum AiClientConfigFormat
    {
        McpServersJson,
        VsCodeServersJson,
        OpenCodeJson,
        CodexToml,
        DshCordisYaml
    }

    public sealed class AiClientEnvironment
    {
        public string UserProfile { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public string AppData { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public string LocalAppData { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    public sealed class AiClientDescriptor
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ConfigPath { get; set; } = string.Empty;
        public string DetectPath { get; set; } = string.Empty;
        public AiClientConfigFormat Format { get; set; }
    }

    public sealed class AiClientDetectionResult
    {
        public AiClientDescriptor Client { get; set; } = new AiClientDescriptor();
        public AiClientStatus Status { get; set; }
        public string? ConfiguredCommand { get; set; }
        public string? ExistingEntryKey { get; set; }
    }

    public sealed class AiClientOperationResult
    {
        public bool Success { get; set; }
        public string ClientId { get; set; } = string.Empty;
        public string ConfigPath { get; set; } = string.Empty;
        public string? BackupPath { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// Detects installed AI clients and safely registers/unregisters Revit MCP in their config files (#5).
    /// Supports JSON (mcpServers, VS Code servers, OpenCode), TOML (Codex), and YAML (DSH).
    /// </summary>
    public sealed class AiClientConfigRegistrar
    {
        public const string DefaultServerName = "Revit-MCP";

        private static readonly JsonDocumentOptions LenientJsonDocOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        private static readonly JsonSerializerOptions WriteJsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly AiClientEnvironment _env;
        private readonly string _serverName;

        public AiClientConfigRegistrar(AiClientEnvironment? env = null, string serverName = DefaultServerName)
        {
            _env = env ?? new AiClientEnvironment();
            _serverName = string.IsNullOrWhiteSpace(serverName) ? DefaultServerName : serverName.Trim();
        }

        public IReadOnlyList<AiClientDescriptor> GetSupportedClients()
        {
            return new List<AiClientDescriptor>
            {
                new AiClientDescriptor
                {
                    Id = "claude-desktop",
                    DisplayName = "Claude Desktop",
                    ConfigPath = Path.Combine(_env.AppData, "Claude", "claude_desktop_config.json"),
                    DetectPath = Path.Combine(_env.AppData, "Claude"),
                    Format = AiClientConfigFormat.McpServersJson
                },
                new AiClientDescriptor
                {
                    Id = "claude-code",
                    DisplayName = "Claude Code",
                    ConfigPath = Path.Combine(_env.UserProfile, ".claude.json"),
                    DetectPath = Path.Combine(_env.UserProfile, ".claude"),
                    Format = AiClientConfigFormat.McpServersJson
                },
                new AiClientDescriptor
                {
                    Id = "cursor",
                    DisplayName = "Cursor",
                    ConfigPath = Path.Combine(_env.UserProfile, ".cursor", "mcp.json"),
                    DetectPath = Path.Combine(_env.UserProfile, ".cursor"),
                    Format = AiClientConfigFormat.McpServersJson
                },
                new AiClientDescriptor
                {
                    Id = "antigravity",
                    DisplayName = "Antigravity",
                    ConfigPath = Path.Combine(_env.UserProfile, ".gemini", "antigravity", "mcp_config.json"),
                    DetectPath = Path.Combine(_env.UserProfile, ".gemini", "antigravity"),
                    Format = AiClientConfigFormat.McpServersJson
                },
                new AiClientDescriptor
                {
                    Id = "windsurf",
                    DisplayName = "Windsurf",
                    ConfigPath = Path.Combine(_env.UserProfile, ".codeium", "windsurf", "mcp_config.json"),
                    DetectPath = Path.Combine(_env.UserProfile, ".codeium", "windsurf"),
                    Format = AiClientConfigFormat.McpServersJson
                },
                new AiClientDescriptor
                {
                    Id = "gemini-cli",
                    DisplayName = "Gemini CLI",
                    ConfigPath = Path.Combine(_env.UserProfile, ".gemini", "settings.json"),
                    DetectPath = Path.Combine(_env.UserProfile, ".gemini"),
                    Format = AiClientConfigFormat.McpServersJson
                },
                new AiClientDescriptor
                {
                    Id = "vscode",
                    DisplayName = "VS Code (Copilot)",
                    ConfigPath = Path.Combine(_env.AppData, "Code", "User", "mcp.json"),
                    DetectPath = Path.Combine(_env.AppData, "Code", "User"),
                    Format = AiClientConfigFormat.VsCodeServersJson
                },
                new AiClientDescriptor
                {
                    Id = "opencode",
                    DisplayName = "OpenCode",
                    ConfigPath = Path.Combine(_env.UserProfile, ".config", "opencode", "opencode.json"),
                    DetectPath = Path.Combine(_env.UserProfile, ".config", "opencode"),
                    Format = AiClientConfigFormat.OpenCodeJson
                },
                new AiClientDescriptor
                {
                    Id = "codex",
                    DisplayName = "Codex (OpenAI)",
                    ConfigPath = Path.Combine(_env.UserProfile, ".codex", "config.toml"),
                    DetectPath = Path.Combine(_env.UserProfile, ".codex"),
                    Format = AiClientConfigFormat.CodexToml
                },
                new AiClientDescriptor
                {
                    Id = "dsh",
                    DisplayName = "DSH",
                    ConfigPath = Path.Combine(_env.UserProfile, ".dsh", "profiles", "desktop", "cordis.patch.yml"),
                    DetectPath = Path.Combine(_env.UserProfile, ".dsh", "profiles", "desktop"),
                    Format = AiClientConfigFormat.DshCordisYaml
                }
            };
        }

        public static string ResolveCliExecutablePath(AiClientEnvironment? env = null)
        {
            AiClientEnvironment e = env ?? new AiClientEnvironment();
            string installed = Path.Combine(e.LocalAppData, McpStorageContext.McpName, "bin", "cli", "RevitMCP.Cli.exe");
            if (File.Exists(installed))
            {
                return installed;
            }

            string defaultInstalled = Path.Combine(e.LocalAppData, "RevitMCP", "bin", "cli", "RevitMCP.Cli.exe");
            if (File.Exists(defaultInstalled))
            {
                return defaultInstalled;
            }

            return installed;
        }

        public List<AiClientDetectionResult> DetectAll()
        {
            var results = new List<AiClientDetectionResult>();
            foreach (AiClientDescriptor client in GetSupportedClients())
            {
                results.Add(Detect(client));
            }
            return results;
        }

        public AiClientDetectionResult Detect(AiClientDescriptor client)
        {
            bool configExists = File.Exists(client.ConfigPath);
            bool installed = configExists || Directory.Exists(client.DetectPath);

            if (!installed)
            {
                return new AiClientDetectionResult
                {
                    Client = client,
                    Status = AiClientStatus.NotInstalled
                };
            }

            if (!configExists)
            {
                return new AiClientDetectionResult
                {
                    Client = client,
                    Status = AiClientStatus.NotConnected
                };
            }

            try
            {
                string content = File.ReadAllText(client.ConfigPath, Encoding.UTF8);
                if (TryFindExistingRegistration(client.Format, content, out string? key, out string? cmd))
                {
                    return new AiClientDetectionResult
                    {
                        Client = client,
                        Status = AiClientStatus.Connected,
                        ExistingEntryKey = key,
                        ConfiguredCommand = cmd
                    };
                }
            }
            catch
            {
                // Treat unreadable config as NotConnected so user can see the client and repair it.
            }

            return new AiClientDetectionResult
            {
                Client = client,
                Status = AiClientStatus.NotConnected
            };
        }

        public AiClientOperationResult Connect(string clientId, string cliExecutablePath)
        {
            AiClientDescriptor? client = GetSupportedClients()
                .FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
            if (client == null)
            {
                return new AiClientOperationResult
                {
                    Success = false,
                    ClientId = clientId,
                    ErrorMessage = $"Unknown AI client '{clientId}'."
                };
            }

            return Connect(client, cliExecutablePath);
        }

        public AiClientOperationResult Connect(AiClientDescriptor client, string cliExecutablePath)
        {
            if (string.IsNullOrWhiteSpace(cliExecutablePath))
            {
                return new AiClientOperationResult
                {
                    Success = false,
                    ClientId = client.Id,
                    ConfigPath = client.ConfigPath,
                    ErrorMessage = "CLI executable path is empty."
                };
            }

            try
            {
                string? dir = Path.GetDirectoryName(client.ConfigPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                string? backupPath = null;
                string existingContent = string.Empty;
                if (File.Exists(client.ConfigPath))
                {
                    existingContent = File.ReadAllText(client.ConfigPath, Encoding.UTF8);
                    backupPath = client.ConfigPath + ".revitmcp.bak";
                    File.Copy(client.ConfigPath, backupPath, overwrite: true);
                }

                string updated = client.Format switch
                {
                    AiClientConfigFormat.McpServersJson => UpsertMcpServersJson(existingContent, cliExecutablePath, isVsCode: false),
                    AiClientConfigFormat.VsCodeServersJson => UpsertMcpServersJson(existingContent, cliExecutablePath, isVsCode: true),
                    AiClientConfigFormat.OpenCodeJson => UpsertOpenCodeJson(existingContent, cliExecutablePath),
                    AiClientConfigFormat.CodexToml => UpsertCodexToml(existingContent, cliExecutablePath),
                    AiClientConfigFormat.DshCordisYaml => UpsertDshCordisYaml(existingContent, cliExecutablePath),
                    _ => throw new NotSupportedException($"Unsupported format: {client.Format}")
                };

                File.WriteAllText(client.ConfigPath, updated, new UTF8Encoding(false));
                return new AiClientOperationResult
                {
                    Success = true,
                    ClientId = client.Id,
                    ConfigPath = client.ConfigPath,
                    BackupPath = backupPath
                };
            }
            catch (Exception ex)
            {
                return new AiClientOperationResult
                {
                    Success = false,
                    ClientId = client.Id,
                    ConfigPath = client.ConfigPath,
                    ErrorMessage = ex.Message
                };
            }
        }

        public AiClientOperationResult Disconnect(string clientId)
        {
            AiClientDescriptor? client = GetSupportedClients()
                .FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));
            if (client == null)
            {
                return new AiClientOperationResult
                {
                    Success = false,
                    ClientId = clientId,
                    ErrorMessage = $"Unknown AI client '{clientId}'."
                };
            }

            return Disconnect(client);
        }

        public AiClientOperationResult Disconnect(AiClientDescriptor client)
        {
            if (!File.Exists(client.ConfigPath))
            {
                return new AiClientOperationResult
                {
                    Success = true,
                    ClientId = client.Id,
                    ConfigPath = client.ConfigPath
                };
            }

            try
            {
                string existingContent = File.ReadAllText(client.ConfigPath, Encoding.UTF8);
                string backupPath = client.ConfigPath + ".revitmcp.bak";
                File.Copy(client.ConfigPath, backupPath, overwrite: true);

                string updated = client.Format switch
                {
                    AiClientConfigFormat.McpServersJson => RemoveFromMcpServersJson(existingContent, isVsCode: false),
                    AiClientConfigFormat.VsCodeServersJson => RemoveFromMcpServersJson(existingContent, isVsCode: true),
                    AiClientConfigFormat.OpenCodeJson => RemoveFromOpenCodeJson(existingContent),
                    AiClientConfigFormat.CodexToml => RemoveFromCodexToml(existingContent),
                    AiClientConfigFormat.DshCordisYaml => RemoveFromDshCordisYaml(existingContent),
                    _ => existingContent
                };

                File.WriteAllText(client.ConfigPath, updated, new UTF8Encoding(false));
                return new AiClientOperationResult
                {
                    Success = true,
                    ClientId = client.Id,
                    ConfigPath = client.ConfigPath,
                    BackupPath = backupPath
                };
            }
            catch (Exception ex)
            {
                return new AiClientOperationResult
                {
                    Success = false,
                    ClientId = client.Id,
                    ConfigPath = client.ConfigPath,
                    ErrorMessage = ex.Message
                };
            }
        }

        private static bool IsRevitMcpCommand(string? command)
        {
            if (string.IsNullOrWhiteSpace(command)) return false;
            return command!.IndexOf("RevitMCP.Cli", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private bool IsRevitMcpKey(string key)
        {
            return string.Equals(key, _serverName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "Revit-MCP", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(key, "RevitMCP", StringComparison.OrdinalIgnoreCase);
        }

        private bool TryFindExistingRegistration(AiClientConfigFormat format, string content, out string? entryKey, out string? command)
        {
            entryKey = null;
            command = null;
            if (string.IsNullOrWhiteSpace(content)) return false;

            switch (format)
            {
                case AiClientConfigFormat.McpServersJson:
                case AiClientConfigFormat.VsCodeServersJson:
                {
                    JsonObject root = ParseJsonObjectOrEmpty(content);
                    string containerKey = format == AiClientConfigFormat.VsCodeServersJson ? "servers" : "mcpServers";
                    if (root[containerKey] is not JsonObject servers) return false;
                    foreach (var kv in servers)
                    {
                        string? cmd = (kv.Value as JsonObject)?["command"]?.GetValue<string>();
                        if (IsRevitMcpCommand(cmd) || IsRevitMcpKey(kv.Key))
                        {
                            entryKey = kv.Key;
                            command = cmd;
                            return true;
                        }
                    }
                    return false;
                }

                case AiClientConfigFormat.OpenCodeJson:
                {
                    JsonObject root = ParseJsonObjectOrEmpty(content);
                    if (root["mcp"] is not JsonObject mcpObj) return false;
                    JsonObject target = mcpObj["servers"] as JsonObject ?? mcpObj;
                    foreach (var kv in target)
                    {
                        if (kv.Value is not JsonObject entry) continue;
                        string? cmd = ExtractOpenCodeCommand(entry);
                        if (IsRevitMcpCommand(cmd) || IsRevitMcpKey(kv.Key))
                        {
                            entryKey = kv.Key;
                            command = cmd;
                            return true;
                        }
                    }
                    return false;
                }

                case AiClientConfigFormat.CodexToml:
                {
                    string[] lines = SplitLines(content);
                    string? currentSection = null;
                    foreach (string line in lines)
                    {
                        string trimmed = line.Trim();
                        if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                        {
                            currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                            continue;
                        }

                        if (currentSection != null && currentSection.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                        {
                            string key = currentSection.Substring("mcp_servers.".Length).Trim('"', '\'');
                            if (trimmed.StartsWith("command", StringComparison.OrdinalIgnoreCase) && trimmed.Contains("="))
                            {
                                string val = trimmed.Substring(trimmed.IndexOf('=') + 1).Trim().Trim('"', '\'');
                                if (IsRevitMcpCommand(val) || IsRevitMcpKey(key))
                                {
                                    entryKey = key;
                                    command = val;
                                    return true;
                                }
                            }
                        }
                    }
                    return false;
                }

                case AiClientConfigFormat.DshCordisYaml:
                {
                    string[] lines = SplitLines(content);
                    if (!TryFindDshServersRange(lines, out int serversStart, out int serversEnd, out int serversIndent))
                    {
                        return false;
                    }

                    int entryIndent = -1;
                    string? currentKey = null;
                    for (int i = serversStart; i < serversEnd; i++)
                    {
                        string line = lines[i];
                        if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        int indent = CountLeadingSpaces(line);
                        string trimmed = line.Trim();
                        if (entryIndent < 0 && indent > serversIndent)
                        {
                            entryIndent = indent;
                        }

                        if (indent == entryIndent && trimmed.EndsWith(":", StringComparison.Ordinal))
                        {
                            currentKey = trimmed.Substring(0, trimmed.Length - 1).Trim('"', '\'');
                            continue;
                        }

                        if (currentKey != null && indent > entryIndent && trimmed.StartsWith("command:", StringComparison.OrdinalIgnoreCase))
                        {
                            string val = trimmed.Substring("command:".Length).Trim().Trim('"', '\'');
                            if (IsRevitMcpCommand(val) || IsRevitMcpKey(currentKey))
                            {
                                entryKey = currentKey;
                                command = val;
                                return true;
                            }
                        }
                    }
                    return false;
                }

                default:
                    return false;
            }
        }

        private string UpsertMcpServersJson(string existingContent, string cliPath, bool isVsCode)
        {
            JsonObject root = ParseJsonObjectOrEmpty(existingContent);
            string containerKey = isVsCode ? "servers" : "mcpServers";
            if (root[containerKey] is not JsonObject servers)
            {
                servers = new JsonObject();
                root[containerKey] = servers;
            }

            string targetKey = _serverName;
            foreach (var kv in servers.ToList())
            {
                string? cmd = (kv.Value as JsonObject)?["command"]?.GetValue<string>();
                if (IsRevitMcpCommand(cmd) || IsRevitMcpKey(kv.Key))
                {
                    targetKey = kv.Key;
                    break;
                }
            }

            var entry = new JsonObject();
            if (isVsCode)
            {
                entry["type"] = "stdio";
            }
            entry["command"] = cliPath;
            entry["args"] = new JsonArray();

            servers[targetKey] = entry;
            return root.ToJsonString(WriteJsonOptions) + Environment.NewLine;
        }

        private string RemoveFromMcpServersJson(string existingContent, bool isVsCode)
        {
            JsonObject root = ParseJsonObjectOrEmpty(existingContent);
            string containerKey = isVsCode ? "servers" : "mcpServers";
            if (root[containerKey] is JsonObject servers)
            {
                foreach (var kv in servers.ToList())
                {
                    string? cmd = (kv.Value as JsonObject)?["command"]?.GetValue<string>();
                    if (IsRevitMcpCommand(cmd) || IsRevitMcpKey(kv.Key))
                    {
                        servers.Remove(kv.Key);
                    }
                }
            }
            return root.ToJsonString(WriteJsonOptions) + Environment.NewLine;
        }

        private string UpsertOpenCodeJson(string existingContent, string cliPath)
        {
            JsonObject root = ParseJsonObjectOrEmpty(existingContent);
            if (root["mcp"] is not JsonObject mcpObj)
            {
                mcpObj = new JsonObject();
                root["mcp"] = mcpObj;
            }

            // Preserve existing mcp.servers layout if present; otherwise use standard OpenCode mcp.<name>.
            JsonObject target = mcpObj["servers"] as JsonObject ?? mcpObj;

            string targetKey = _serverName;
            foreach (var kv in target.ToList())
            {
                if (kv.Value is not JsonObject existing) continue;
                string? cmd = ExtractOpenCodeCommand(existing);
                if (IsRevitMcpCommand(cmd) || IsRevitMcpKey(kv.Key))
                {
                    targetKey = kv.Key;
                    break;
                }
            }

            string normalizedPath = cliPath.Replace('\\', '/');
            var entry = new JsonObject
            {
                ["type"] = "local",
                ["command"] = new JsonArray(normalizedPath),
                ["enabled"] = true
            };

            target[targetKey] = entry;
            return root.ToJsonString(WriteJsonOptions) + Environment.NewLine;
        }

        private string RemoveFromOpenCodeJson(string existingContent)
        {
            JsonObject root = ParseJsonObjectOrEmpty(existingContent);
            if (root["mcp"] is JsonObject mcpObj)
            {
                JsonObject target = mcpObj["servers"] as JsonObject ?? mcpObj;
                foreach (var kv in target.ToList())
                {
                    if (kv.Value is not JsonObject existing) continue;
                    string? cmd = ExtractOpenCodeCommand(existing);
                    if (IsRevitMcpCommand(cmd) || IsRevitMcpKey(kv.Key))
                    {
                        target.Remove(kv.Key);
                    }
                }
            }
            return root.ToJsonString(WriteJsonOptions) + Environment.NewLine;
        }

        private string UpsertCodexToml(string existingContent, string cliPath)
        {
            string cleaned = RemoveFromCodexToml(existingContent).TrimEnd();
            string escapedPath = cliPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
            string section = $"[mcp_servers.\"{_serverName}\"]\ncommand = \"{escapedPath}\"\nargs = []\n";

            if (string.IsNullOrEmpty(cleaned))
            {
                return section;
            }

            return cleaned + "\n\n" + section;
        }

        private string RemoveFromCodexToml(string existingContent)
        {
            if (string.IsNullOrWhiteSpace(existingContent)) return string.Empty;

            string[] lines = SplitLines(existingContent);
            var blocks = new List<(string? Section, List<string> Lines)>();
            string? currentSection = null;
            var currentLines = new List<string>();

            foreach (string line in lines)
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
                {
                    blocks.Add((currentSection, currentLines));
                    currentSection = trimmed.Substring(1, trimmed.Length - 2).Trim();
                    currentLines = new List<string> { line };
                }
                else
                {
                    currentLines.Add(line);
                }
            }
            blocks.Add((currentSection, currentLines));

            var kept = new List<string>();
            foreach (var block in blocks)
            {
                bool isTarget = false;
                if (block.Section != null && block.Section.StartsWith("mcp_servers.", StringComparison.OrdinalIgnoreCase))
                {
                    string key = block.Section.Substring("mcp_servers.".Length).Trim('"', '\'');
                    if (IsRevitMcpKey(key) || block.Lines.Any(l => IsRevitMcpCommand(l)))
                    {
                        isTarget = true;
                    }
                }

                if (!isTarget)
                {
                    kept.AddRange(block.Lines);
                }
            }

            return string.Join("\n", kept).TrimEnd() + (kept.Count > 0 ? "\n" : string.Empty);
        }

        private string UpsertDshCordisYaml(string existingContent, string cliPath)
        {
            string cleaned = RemoveFromDshCordisYaml(existingContent);
            string[] lines = string.IsNullOrEmpty(cleaned) ? Array.Empty<string>() : SplitLines(cleaned);

            if (TryFindDshServersRange(lines, out int serversStart, out int serversEnd, out int serversIndent))
            {
                int entryIndent = serversIndent + 2;
                string pad = new string(' ', entryIndent);
                string propPad = new string(' ', entryIndent + 2);
                var insertLines = new List<string>
                {
                    $"{pad}{_serverName}:",
                    $"{propPad}transport: stdio",
                    $"{propPad}command: {cliPath}",
                    $"{propPad}args: []",
                    $"{propPad}enabled: true",
                    $"{propPad}startupTimeoutMs: 60000",
                    $"{propPad}toolLoading: on-demand"
                };

                var output = new List<string>(lines.Length + insertLines.Count);
                output.AddRange(lines.Take(serversEnd));
                output.AddRange(insertLines);
                output.AddRange(lines.Skip(serversEnd));
                return string.Join("\n", output).TrimEnd() + "\n";
            }

            string block =
                "- id: mcp-manager\n" +
                "  name: \"@deepseek-ai/dsh-mcp-manager\"\n" +
                "  config:\n" +
                "    servers:\n" +
                $"      {_serverName}:\n" +
                "        transport: stdio\n" +
                $"        command: {cliPath}\n" +
                "        args: []\n" +
                "        enabled: true\n" +
                "        startupTimeoutMs: 60000\n" +
                "        toolLoading: on-demand\n";

            string trimmed = cleaned.TrimEnd();
            return string.IsNullOrEmpty(trimmed) ? block : trimmed + "\n" + block;
        }

        private string RemoveFromDshCordisYaml(string existingContent)
        {
            if (string.IsNullOrWhiteSpace(existingContent)) return string.Empty;

            string[] lines = SplitLines(existingContent);
            if (!TryFindDshServersRange(lines, out int serversStart, out int serversEnd, out int serversIndent))
            {
                return existingContent;
            }

            var output = new List<string>(lines.Length);
            output.AddRange(lines.Take(serversStart));

            int i = serversStart;
            int entryIndent = -1;
            while (i < serversEnd)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                {
                    output.Add(line);
                    i++;
                    continue;
                }

                int indent = CountLeadingSpaces(line);
                if (entryIndent < 0 && indent > serversIndent)
                {
                    entryIndent = indent;
                }

                string trimmed = line.Trim();
                if (indent == entryIndent && trimmed.EndsWith(":", StringComparison.Ordinal))
                {
                    string key = trimmed.Substring(0, trimmed.Length - 1).Trim('"', '\'');
                    int blockEnd = i + 1;
                    bool hasRevitCmd = false;
                    while (blockEnd < serversEnd)
                    {
                        string nextLine = lines[blockEnd];
                        if (!string.IsNullOrWhiteSpace(nextLine) &&
                            !nextLine.TrimStart().StartsWith("#", StringComparison.Ordinal) &&
                            CountLeadingSpaces(nextLine) <= entryIndent)
                        {
                            break;
                        }
                        if (IsRevitMcpCommand(nextLine))
                        {
                            hasRevitCmd = true;
                        }
                        blockEnd++;
                    }

                    if (!IsRevitMcpKey(key) && !hasRevitCmd)
                    {
                        for (int j = i; j < blockEnd; j++)
                        {
                            output.Add(lines[j]);
                        }
                    }

                    i = blockEnd;
                    continue;
                }

                output.Add(line);
                i++;
            }

            output.AddRange(lines.Skip(serversEnd));
            return string.Join("\n", output).TrimEnd() + "\n";
        }

        private static bool TryFindDshServersRange(string[] lines, out int serversStart, out int serversEnd, out int serversIndent)
        {
            serversStart = -1;
            serversEnd = -1;
            serversIndent = -1;

            int managerIdx = -1;
            int managerIndent = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed == "- id: mcp-manager" || trimmed == "id: mcp-manager")
                {
                    managerIdx = i;
                    managerIndent = CountLeadingSpaces(lines[i]);
                    break;
                }
            }

            if (managerIdx < 0) return false;

            int managerEnd = lines.Length;
            for (int i = managerIdx + 1; i < lines.Length; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                if (CountLeadingSpaces(line) <= managerIndent && line.TrimStart().StartsWith("-", StringComparison.Ordinal))
                {
                    managerEnd = i;
                    break;
                }
            }

            for (int i = managerIdx + 1; i < managerEnd; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed == "servers:")
                {
                    serversIndent = CountLeadingSpaces(lines[i]);
                    serversStart = i + 1;
                    serversEnd = managerEnd;
                    for (int j = serversStart; j < managerEnd; j++)
                    {
                        string nextLine = lines[j];
                        if (string.IsNullOrWhiteSpace(nextLine) || nextLine.TrimStart().StartsWith("#", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        if (CountLeadingSpaces(nextLine) <= serversIndent)
                        {
                            serversEnd = j;
                            break;
                        }
                    }
                    return true;
                }
            }

            return false;
        }

        private static JsonObject ParseJsonObjectOrEmpty(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
            {
                return new JsonObject();
            }

            JsonNode? parsed = JsonNode.Parse(content, null, LenientJsonDocOptions);
            return parsed as JsonObject ?? new JsonObject();
        }

        private static string? ExtractOpenCodeCommand(JsonObject entry)
        {
            if (entry["command"] is JsonArray cmdArr && cmdArr.Count > 0)
            {
                return cmdArr[0]?.GetValue<string>();
            }
            return entry["command"]?.GetValue<string>();
        }

        private static string[] SplitLines(string text)
        {
            return text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        }

        private static int CountLeadingSpaces(string line)
        {
            int count = 0;
            while (count < line.Length && line[count] == ' ')
            {
                count++;
            }
            return count;
        }
    }
}
