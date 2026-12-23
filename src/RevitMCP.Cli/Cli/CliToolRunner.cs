using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Cli
{
    /// <summary>
    /// Direct CLI invocation mode for MCP tools so terminal agents (Claude Code, OpenCode, etc.)
    /// can discover and run tools on demand without loading all MCP tool schemas into context (#1).
    /// </summary>
    public sealed class CliToolRunner
    {
        private static readonly JsonSerializerOptions PrettyJsonOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            WriteIndented = false,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private readonly McpToolRegistry _registry;
        private readonly RevitSessionRouter _router;
        private readonly McpToolContext _context;

        public CliToolRunner(
            McpToolRegistry? registry = null,
            RevitSessionRouter? router = null,
            McpToolContext? context = null)
        {
            _router = router ?? new RevitSessionRouter();
            var jobManager = new McpJobManager();
            _registry = registry ?? McpToolRegistry.CreateDefault(jobManager);
            _context = context ?? new McpToolContext(_router, new AgentKnowledgeManager(), CompactJsonOptions);
        }

        /// <summary>
        /// Checks whether the command-line arguments represent a direct CLI subcommand
        /// (tools/list, help, call, or a known tool name in snake_case or kebab-case).
        /// </summary>
        public bool IsCliSubcommand(string[] args, out int commandIndex)
        {
            commandIndex = -1;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.IsNullOrEmpty(a)) continue;

                // Skip global options that take a value
                string lower = a.ToLowerInvariant();
                if (lower == "--mcp-name" || lower == "--name" || lower == "--profile" || lower == "--set-profile")
                {
                    i++;
                    continue;
                }

                if (a.StartsWith("-"))
                {
                    continue;
                }

                commandIndex = i;
                return lower == "tools" ||
                       lower == "list" ||
                       lower == "call" ||
                       lower == "help" ||
                       TryResolveTool(a, out _);
            }

            return false;
        }

        public bool TryResolveTool(string name, out IMcpTool? tool)
        {
            if (_registry.TryGetTool(name, out tool) && tool != null)
            {
                return true;
            }

            string snake = name.Replace('-', '_');
            if (_registry.TryGetTool(snake, out tool) && tool != null)
            {
                return true;
            }

            tool = null;
            return false;
        }

        public async Task<int> RunAsync(
            string[] commandArgs,
            TextWriter stdout,
            TextWriter stderr,
            TextReader stdin,
            CancellationToken cancellationToken = default)
        {
            if (commandArgs == null || commandArgs.Length == 0)
            {
                PrintToolsList(stdout, asJson: false);
                return 0;
            }

            string cmd = commandArgs[0];
            string lower = cmd.ToLowerInvariant();

            if (lower == "tools" || lower == "list")
            {
                bool asJson = commandArgs.Skip(1).Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
                PrintToolsList(stdout, asJson);
                return 0;
            }

            if (lower == "help")
            {
                if (commandArgs.Length < 2)
                {
                    PrintToolsList(stdout, asJson: false);
                    return 0;
                }

                if (!TryResolveTool(commandArgs[1], out IMcpTool? helpTool) || helpTool == null)
                {
                    await stderr.WriteLineAsync($"Unknown tool '{commandArgs[1]}'. Run 'RevitMCP.Cli tools' to list available tools.").ConfigureAwait(false);
                    return 1;
                }

                bool asJson = commandArgs.Skip(2).Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
                PrintToolHelp(helpTool, stdout, asJson);
                return 0;
            }

            string toolArg;
            int argStart;
            if (lower == "call")
            {
                if (commandArgs.Length < 2)
                {
                    await stderr.WriteLineAsync("Usage: RevitMCP.Cli call <tool-name> [--json <json|@file|->] [--param value ...]").ConfigureAwait(false);
                    return 1;
                }
                toolArg = commandArgs[1];
                argStart = 2;
            }
            else
            {
                toolArg = cmd;
                argStart = 1;
            }

            if (!TryResolveTool(toolArg, out IMcpTool? tool) || tool == null)
            {
                await stderr.WriteLineAsync($"Unknown tool '{toolArg}'. Run 'RevitMCP.Cli tools' to list available tools.").ConfigureAwait(false);
                return 1;
            }

            string[] rest = commandArgs.Skip(argStart).ToArray();
            if (rest.Any(a => a == "--help" || a == "-h"))
            {
                bool asJson = rest.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
                PrintToolHelp(tool, stdout, asJson);
                return 0;
            }

            JsonObject? schema = _registry.GetToolSchema(tool.Name);
            if (!TryParseToolArguments(rest, schema, stdin, out JsonObject parsedArgs, out bool rawOutput, out string? parseError))
            {
                await stderr.WriteLineAsync(parseError ?? "Invalid arguments.").ConfigureAwait(false);
                return 1;
            }

            int? requestedPid = null;
            if (parsedArgs.TryGetPropertyValue("processId", out JsonNode? pidNode) && pidNode != null)
            {
                try
                {
                    requestedPid = pidNode.GetValue<int>();
                }
                catch
                {
                    await stderr.WriteLineAsync("processId must be an integer (Revit process ID).").ConfigureAwait(false);
                    return 1;
                }

                if (requestedPid <= 0)
                {
                    await stderr.WriteLineAsync("processId must be a positive Revit process ID.").ConfigureAwait(false);
                    return 1;
                }
            }

            JsonRpcResponse response;
            try
            {
                using IDisposable toolScope = _context.PushToolName(tool.Name);
                using IDisposable? pidScope = requestedPid.HasValue ? _router.UseInstance(requestedPid.Value) : null;
                response = await tool.ExecuteAsync(_context, 1, parsedArgs, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await stderr.WriteLineAsync("Operation cancelled.").ConfigureAwait(false);
                return 130;
            }
            catch (Exception ex)
            {
                await stderr.WriteLineAsync($"Tool execution error: {ex.Message}").ConfigureAwait(false);
                return 1;
            }

            return await WriteResponseAsync(response, rawOutput, stdout, stderr).ConfigureAwait(false);
        }

        private void PrintToolsList(TextWriter stdout, bool asJson)
        {
            var ordered = _registry.GetAllTools()
                .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (asJson)
            {
                var arr = new JsonArray();
                foreach (IMcpTool t in ordered)
                {
                    arr.Add(new JsonObject
                    {
                        ["name"] = t.Name,
                        ["cliName"] = t.Name.Replace('_', '-'),
                        ["summary"] = ExtractFirstSentence(t.Description)
                    });
                }
                stdout.WriteLine(arr.ToJsonString(PrettyJsonOptions));
                return;
            }

            stdout.WriteLine($"Available tools ({ordered.Count}):");
            stdout.WriteLine("Run 'RevitMCP.Cli <tool-name> --help' for parameters and usage.");
            stdout.WriteLine();
            int pad = ordered.Count > 0 ? ordered.Max(t => t.Name.Length) + 2 : 24;
            foreach (IMcpTool t in ordered)
            {
                stdout.WriteLine($"  {t.Name.PadRight(pad)}{ExtractFirstSentence(t.Description)}");
            }
        }

        private void PrintToolHelp(IMcpTool tool, TextWriter stdout, bool asJson)
        {
            JsonObject? schema = _registry.GetToolSchema(tool.Name);
            if (asJson)
            {
                stdout.WriteLine((schema ?? new JsonObject { ["name"] = tool.Name }).ToJsonString(PrettyJsonOptions));
                return;
            }

            stdout.WriteLine($"{tool.Name} (alias: {tool.Name.Replace('_', '-')})");
            stdout.WriteLine();
            stdout.WriteLine(tool.Description);
            stdout.WriteLine();
            stdout.WriteLine($"Usage: RevitMCP.Cli {tool.Name} [--param value ...] [--json '<object>'|@file|-] [--raw]");

            JsonObject? inputSchema = schema?["inputSchema"] as JsonObject;
            JsonObject? props = inputSchema?["properties"] as JsonObject;
            var requiredSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (inputSchema?["required"] is JsonArray reqArr)
            {
                foreach (JsonNode? n in reqArr)
                {
                    string? r = n?.GetValue<string>();
                    if (!string.IsNullOrEmpty(r)) requiredSet.Add(r!);
                }
            }

            if (props != null && props.Count > 0)
            {
                stdout.WriteLine();
                stdout.WriteLine("Parameters:");
                foreach (var kv in props)
                {
                    JsonObject? propObj = kv.Value as JsonObject;
                    string typeName = propObj?["type"]?.GetValue<string>() ?? "any";
                    string reqMark = requiredSet.Contains(kv.Key) ? " (required)" : string.Empty;
                    string enumPart = string.Empty;
                    if (propObj?["enum"] is JsonArray enumArr && enumArr.Count > 0)
                    {
                        enumPart = " [" + string.Join("|", enumArr.Select(e => e?.ToString())) + "]";
                    }
                    string desc = propObj?["description"]?.GetValue<string>() ?? string.Empty;
                    stdout.WriteLine($"  --{kv.Key} <{typeName}>{reqMark}{enumPart}");
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        stdout.WriteLine($"      {desc}");
                    }
                }
            }
        }

        public static bool TryParseToolArguments(
            string[] args,
            JsonObject? toolSchema,
            TextReader stdin,
            out JsonObject result,
            out bool rawOutput,
            out string? error)
        {
            result = new JsonObject();
            rawOutput = false;
            error = null;

            JsonObject? properties = (toolSchema?["inputSchema"] as JsonObject)?["properties"] as JsonObject;
            var canonicalNames = new Dictionary<string, (string Canonical, JsonObject? PropSchema)>(StringComparer.OrdinalIgnoreCase);
            if (properties != null)
            {
                foreach (var kv in properties)
                {
                    var propSchema = kv.Value as JsonObject;
                    canonicalNames[kv.Key] = (kv.Key, propSchema);
                    canonicalNames[NormalizeKey(kv.Key)] = (kv.Key, propSchema);
                }
            }

            for (int i = 0; i < args.Length; i++)
            {
                string token = args[i];
                if (token == "--raw")
                {
                    rawOutput = true;
                    continue;
                }

                if (token == "--json" || token == "-j" || token.StartsWith("--json=", StringComparison.Ordinal))
                {
                    string jsonInput;
                    if (token.StartsWith("--json=", StringComparison.Ordinal))
                    {
                        jsonInput = token.Substring("--json=".Length);
                    }
                    else
                    {
                        if (i + 1 >= args.Length)
                        {
                            error = "Missing value for --json.";
                            return false;
                        }
                        jsonInput = args[++i];
                    }

                    if (!TryLoadJsonObject(jsonInput, stdin, out JsonObject? loaded, out error))
                    {
                        return false;
                    }

                    if (loaded != null)
                    {
                        foreach (var kv in loaded)
                        {
                            result[kv.Key] = kv.Value?.DeepClone();
                        }
                    }
                    continue;
                }

                if (!token.StartsWith("--", StringComparison.Ordinal))
                {
                    error = $"Unexpected positional argument '{token}'. Use --<param> <value> or --json '{{...}}'.";
                    return false;
                }

                string rawKey;
                string? inlineVal = null;
                int eqIdx = token.IndexOf('=');
                if (eqIdx > 2)
                {
                    rawKey = token.Substring(2, eqIdx - 2);
                    inlineVal = token.Substring(eqIdx + 1);
                }
                else
                {
                    rawKey = token.Substring(2);
                }

                if (string.IsNullOrWhiteSpace(rawKey))
                {
                    error = $"Invalid flag '{token}'.";
                    return false;
                }

                string canonicalKey = rawKey;
                JsonObject? propSchema = null;
                if (canonicalNames.TryGetValue(rawKey, out var exact))
                {
                    canonicalKey = exact.Canonical;
                    propSchema = exact.PropSchema;
                }
                else if (canonicalNames.TryGetValue(NormalizeKey(rawKey), out var norm))
                {
                    canonicalKey = norm.Canonical;
                    propSchema = norm.PropSchema;
                }

                string? schemaType = propSchema?["type"]?.GetValue<string>();
                string? rawValue = inlineVal;

                if (rawValue == null)
                {
                    bool isBool = string.Equals(schemaType, "boolean", StringComparison.OrdinalIgnoreCase);
                    bool nextIsValue = i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal);

                    if (isBool)
                    {
                        if (nextIsValue && bool.TryParse(args[i + 1], out _))
                        {
                            rawValue = args[++i];
                        }
                        else
                        {
                            result[canonicalKey] = JsonValue.Create(true);
                            continue;
                        }
                    }
                    else
                    {
                        if (i + 1 >= args.Length)
                        {
                            error = $"Missing value for --{rawKey}.";
                            return false;
                        }
                        rawValue = args[++i];
                    }
                }

                if (!TryConvertValue(rawValue, schemaType, propSchema, out JsonNode? converted, out string? convErr))
                {
                    error = $"Invalid value for --{canonicalKey}: {convErr}";
                    return false;
                }

                if (string.Equals(schemaType, "array", StringComparison.OrdinalIgnoreCase) &&
                    result[canonicalKey] is JsonArray existingArr &&
                    converted is JsonArray newArr)
                {
                    foreach (JsonNode? item in newArr)
                    {
                        existingArr.Add(item?.DeepClone());
                    }
                }
                else
                {
                    result[canonicalKey] = converted;
                }
            }

            return true;
        }

        private static bool TryLoadJsonObject(string source, TextReader stdin, out JsonObject? obj, out string? error)
        {
            obj = null;
            error = null;
            string raw;
            try
            {
                if (source == "-")
                {
                    raw = stdin.ReadToEnd();
                }
                else if (source.StartsWith("@", StringComparison.Ordinal) && source.Length > 1)
                {
                    string filePath = source.Substring(1);
                    if (!File.Exists(filePath))
                    {
                        error = $"JSON argument file not found: {filePath}";
                        return false;
                    }
                    raw = File.ReadAllText(filePath, Encoding.UTF8);
                }
                else
                {
                    raw = source;
                }

                JsonNode? parsed = JsonNode.Parse(raw);
                if (parsed is not JsonObject jsonObj)
                {
                    error = "--json payload must be a JSON object.";
                    return false;
                }

                obj = jsonObj;
                return true;
            }
            catch (Exception ex)
            {
                error = $"Failed to parse --json payload: {ex.Message}";
                return false;
            }
        }

        private static bool TryConvertValue(
            string rawValue,
            string? schemaType,
            JsonObject? propSchema,
            out JsonNode? node,
            out string? error)
        {
            node = null;
            error = null;

            switch (schemaType?.ToLowerInvariant())
            {
                case "boolean":
                    if (bool.TryParse(rawValue, out bool b))
                    {
                        node = JsonValue.Create(b);
                        return true;
                    }
                    error = $"expected boolean ('true' or 'false'), got '{rawValue}'.";
                    return false;

                case "integer":
                    if (long.TryParse(rawValue, NumberStyles.Integer, CultureInfo.InvariantCulture, out long l))
                    {
                        node = JsonValue.Create(l);
                        return true;
                    }
                    error = $"expected integer, got '{rawValue}'.";
                    return false;

                case "number":
                    if (double.TryParse(rawValue, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double d))
                    {
                        node = JsonValue.Create(d);
                        return true;
                    }
                    error = $"expected number, got '{rawValue}'.";
                    return false;

                case "array":
                    string trimmed = rawValue.Trim();
                    if (trimmed.StartsWith("[", StringComparison.Ordinal))
                    {
                        try
                        {
                            JsonNode? parsed = JsonNode.Parse(trimmed);
                            if (parsed is JsonArray arr)
                            {
                                node = arr;
                                return true;
                            }
                        }
                        catch (Exception ex)
                        {
                            error = $"invalid JSON array: {ex.Message}";
                            return false;
                        }
                    }

                    string? itemType = (propSchema?["items"] as JsonObject)?["type"]?.GetValue<string>();
                    var resultArr = new JsonArray();
                    string[] parts = rawValue.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string part in parts)
                    {
                        string p = part.Trim();
                        if (!TryConvertValue(p, itemType ?? "string", null, out JsonNode? itemNode, out error))
                        {
                            return false;
                        }
                        resultArr.Add(itemNode);
                    }
                    node = resultArr;
                    return true;

                case "object":
                    try
                    {
                        JsonNode? parsed = JsonNode.Parse(rawValue);
                        if (parsed is JsonObject obj)
                        {
                            node = obj;
                            return true;
                        }
                        error = "expected JSON object.";
                        return false;
                    }
                    catch (Exception ex)
                    {
                        error = $"invalid JSON object: {ex.Message}";
                        return false;
                    }

                default:
                    node = JsonValue.Create(rawValue);
                    return true;
            }
        }

        private static async Task<int> WriteResponseAsync(
            JsonRpcResponse response,
            bool rawOutput,
            TextWriter stdout,
            TextWriter stderr)
        {
            if (response.Error != null)
            {
                string errText = rawOutput
                    ? JsonSerializer.Serialize(response, PrettyJsonOptions)
                    : $"Error ({response.Error.Code}): {response.Error.Message}";
                await stderr.WriteLineAsync(errText).ConfigureAwait(false);
                return 1;
            }

            if (rawOutput)
            {
                await stdout.WriteLineAsync(JsonSerializer.Serialize(response, PrettyJsonOptions)).ConfigureAwait(false);
                return 0;
            }

            JsonNode? resultNode = response.Result != null
                ? JsonSerializer.SerializeToNode(response.Result, CompactJsonOptions)
                : null;

            bool isError = resultNode?["isError"]?.GetValue<bool>() == true;
            if (resultNode?["content"] is JsonArray contentArr)
            {
                var sb = new StringBuilder();
                foreach (JsonNode? block in contentArr)
                {
                    string? blockType = block?["type"]?.GetValue<string>();
                    if (string.Equals(blockType, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        string? text = block?["text"]?.GetValue<string>();
                        if (!string.IsNullOrEmpty(text))
                        {
                            if (sb.Length > 0) sb.AppendLine();
                            sb.Append(text);
                        }
                    }
                    else if (string.Equals(blockType, "image", StringComparison.OrdinalIgnoreCase))
                    {
                        string? mime = block?["mimeType"]?.GetValue<string>() ?? "image/png";
                        int len = block?["data"]?.GetValue<string>()?.Length ?? 0;
                        if (sb.Length > 0) sb.AppendLine();
                        sb.Append($"[image: {mime}, {len} base64 chars]");
                    }
                }

                string output = sb.ToString();
                if (isError)
                {
                    await stderr.WriteLineAsync(output).ConfigureAwait(false);
                    return 1;
                }

                await stdout.WriteLineAsync(output).ConfigureAwait(false);
                return 0;
            }

            string fallback = resultNode != null
                ? resultNode.ToJsonString(PrettyJsonOptions)
                : "{}";
            await stdout.WriteLineAsync(fallback).ConfigureAwait(false);
            return isError ? 1 : 0;
        }

        private static string NormalizeKey(string key)
        {
            var sb = new StringBuilder(key.Length);
            foreach (char c in key)
            {
                if (c != '-' && c != '_')
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
            }
            return sb.ToString();
        }

        private static string ExtractFirstSentence(string? description)
        {
            if (string.IsNullOrWhiteSpace(description)) return string.Empty;
            string singleLine = description!.Replace("\r", " ").Replace("\n", " ").Trim();
            int dot = singleLine.IndexOf(". ", StringComparison.Ordinal);
            if (dot > 0 && dot < 120)
            {
                return singleLine.Substring(0, dot + 1);
            }
            return singleLine.Length <= 120 ? singleLine : singleLine.Substring(0, 117) + "...";
        }
    }
}
