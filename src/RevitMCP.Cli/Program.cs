using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Cli;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Updates;
using RevitMCP.Shared;
using RevitMCP.Shared.Setup;

namespace RevitMCP.Cli
{
    public static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            var utf8NoBom = new UTF8Encoding(false);
            Console.InputEncoding = utf8NoBom;
            Console.OutputEncoding = utf8NoBom;

            string? mcpName = null;
            string? cliProfileArg = null;
            string? setProfileArg = null;
            bool showProfile = false;
            bool update = false;
            bool install = false;
            bool waitForRevit = false;
            int subcommandIndex = -1;

            for (int i = 0; i < args.Length; i++)
            {
                string rawArg = args[i];
                string arg = rawArg.ToLowerInvariant();

                // Stop parsing global server flags once a positional subcommand begins
                // so '<tool> --help' is handled by the tool rather than top-level help.
                if (!rawArg.StartsWith("-", StringComparison.Ordinal))
                {
                    subcommandIndex = i;
                    break;
                }

                if (arg == "--version" || arg == "-v")
                {
                    Console.WriteLine($"Revit MCP Server v{Mcp.VersionInfo.Current}");
                    return 0;
                }

                if (arg == "--help" || arg == "-h")
                {
                    PrintTopLevelHelp();
                    return 0;
                }

                if ((arg == "--mcp-name" || arg == "--name") && i + 1 < args.Length)
                {
                    mcpName = args[++i];
                }
                else if (arg == "--profile")
                {
                    if (i + 1 >= args.Length)
                    {
                        await Console.Error.WriteLineAsync("Missing value for --profile. Expected 'full' or 'code'.").ConfigureAwait(false);
                        return 1;
                    }
                    cliProfileArg = args[++i];
                }
                else if (arg.StartsWith("--profile="))
                {
                    cliProfileArg = rawArg.Substring("--profile=".Length);
                }
                else if (arg == "--set-profile")
                {
                    if (i + 1 >= args.Length)
                    {
                        await Console.Error.WriteLineAsync("Missing value for --set-profile. Expected 'full' or 'code'.").ConfigureAwait(false);
                        return 1;
                    }
                    setProfileArg = args[++i];
                }
                else if (arg.StartsWith("--set-profile="))
                {
                    setProfileArg = rawArg.Substring("--set-profile=".Length);
                }
                else if (arg == "--show-profile")
                {
                    showProfile = true;
                }
                else if (arg == "--update" || arg == "--check-update")
                {
                    update = true;
                }
                else if (arg == "--install")
                {
                    install = true;
                }
                else if (arg == "--wait")
                {
                    waitForRevit = true;
                }
            }

            if (cliProfileArg != null && !McpToolProfileResolver.TryParse(cliProfileArg, out _))
            {
                await Console.Error.WriteLineAsync($"Invalid --profile '{cliProfileArg}'. Expected 'full' or 'code'.").ConfigureAwait(false);
                return 1;
            }

            McpStorageContext.Initialize(mcpName);
            string settingsPath = McpToolProfileResolver.GetSettingsFilePath(McpStorageContext.RootDirectory);

            if (subcommandIndex >= 0)
            {
                string[] subArgs = args.Skip(subcommandIndex).ToArray();
                string subCmd = subArgs[0].ToLowerInvariant();
                if (subCmd == "connect" || subCmd == "disconnect")
                {
                    return RunConnectCommand(subArgs);
                }

                using var cliCts = new CancellationTokenSource();
                Console.CancelKeyPress += (s, e) =>
                {
                    e.Cancel = true;
                    cliCts.Cancel();
                };

                var runner = new CliToolRunner();
                return await runner.RunAsync(subArgs, Console.Out, Console.Error, Console.In, cliCts.Token).ConfigureAwait(false);
            }

            if (setProfileArg != null)
            {
                if (!McpToolProfileResolver.TryParse(setProfileArg, out McpToolProfile targetProfile))
                {
                    await Console.Error.WriteLineAsync($"Invalid --set-profile '{setProfileArg}'. Expected 'full' or 'code'.").ConfigureAwait(false);
                    return 1;
                }

                string normalized = targetProfile == McpToolProfile.Code ? "code" : "full";
                McpUserSettings settings = McpToolProfileResolver.LoadSettings(settingsPath);
                settings.ToolProfile = normalized;
                McpToolProfileResolver.SaveSettings(settingsPath, settings);
                Console.WriteLine($"Tool profile saved as '{normalized}' in {settingsPath}");
                return 0;
            }

            ResolvedToolProfile resolvedProfile = McpToolProfileResolver.Resolve(
                cliProfileArg,
                Environment.GetEnvironmentVariable(McpToolProfileResolver.EnvVarName),
                settingsPath);

            if (showProfile)
            {
                Console.WriteLine($"profile: {resolvedProfile.ProfileName}");
                Console.WriteLine($"source: {resolvedProfile.Source}");
                Console.WriteLine($"settings: {settingsPath}");
                return 0;
            }

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (s, e) =>
            {
                e.Cancel = true;
                cts.Cancel();
            };

            if (update)
            {
                return await UpdateCommand.RunAsync(install, waitForRevit, cts.Token).ConfigureAwait(false);
            }

            var server = new McpServer(resolvedProfile.Profile);
            try
            {
                await server.RunAsync(cts.Token).ConfigureAwait(false);
                return 0;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"Fatal MCP server error: {ex}").ConfigureAwait(false);
                return 1;
            }
        }

        private static void PrintTopLevelHelp()
        {
            Console.WriteLine("Revit MCP CLI Server");
            Console.WriteLine("Usage:");
            Console.WriteLine("  RevitMCP.Cli [options]                            Start MCP stdio server");
            Console.WriteLine("  RevitMCP.Cli tools [--json]                       List all available tools for direct CLI use");
            Console.WriteLine("  RevitMCP.Cli <tool-name> --help                   Show parameters for a specific tool");
            Console.WriteLine("  RevitMCP.Cli <tool-name> [--param val | --json …] Invoke a tool directly without MCP server overhead");
            Console.WriteLine("  RevitMCP.Cli connect [--list | <client> | --all]  Auto-configure installed AI apps");
            Console.WriteLine("  RevitMCP.Cli disconnect <client>                  Remove Revit MCP from an AI app config");
            Console.WriteLine();
            Console.WriteLine("Options:");
            Console.WriteLine("  --profile <full|code>      Tool profile for this run (default: code)");
            Console.WriteLine("  --set-profile <full|code>  Save default tool profile to %LocalAppData%\\RevitMCP\\data\\settings.json and exit");
            Console.WriteLine("  --show-profile             Print the active tool profile, its source, and settings file path");
            Console.WriteLine("  --mcp-name, --name <name>  Override MCP instance name (default: RevitMCP)");
            Console.WriteLine("  --update, --check-update   Check GitHub for a newer release and exit");
            Console.WriteLine("  --install                  With --update: download, verify and run the installer");
            Console.WriteLine("  --wait                     With --update --install: wait for Revit to close");
            Console.WriteLine("  --version, -v              Show version information");
            Console.WriteLine("  --help, -h                 Show help");
            Console.WriteLine();
            Console.WriteLine("Environment: REVITMCP_TOOL_PROFILE=full|code overrides saved settings (CLI --profile takes precedence).");
            Console.WriteLine();
            Console.WriteLine("Update exit codes: 0 up to date or installer started, 1 error,");
            Console.WriteLine("2 update available (check only), 3 Revit is running (use --wait).");
        }

        private static int RunConnectCommand(string[] subArgs)
        {
            bool isDisconnect = subArgs[0].Equals("disconnect", StringComparison.OrdinalIgnoreCase);
            var registrar = new AiClientConfigRegistrar();

            if (subArgs.Length == 1 || subArgs.Contains("--help") || subArgs.Contains("-h") || subArgs.Contains("--list"))
            {
                List<AiClientDetectionResult> detected = registrar.DetectAll();
                Console.WriteLine("Supported AI apps:");
                foreach (AiClientDetectionResult item in detected)
                {
                    string statusText = item.Status switch
                    {
                        AiClientStatus.Connected => "Connected",
                        AiClientStatus.NotConnected => "Not connected",
                        _ => "Not installed"
                    };
                    Console.WriteLine($"  {item.Client.Id.PadRight(16)} {item.Client.DisplayName.PadRight(20)} [{statusText}]  {item.Client.ConfigPath}");
                }
                Console.WriteLine();
                Console.WriteLine("Usage: RevitMCP.Cli connect <client-id> | --all");
                Console.WriteLine("       RevitMCP.Cli disconnect <client-id>");
                return 0;
            }

            string cliPath = Environment.ProcessPath ?? AiClientConfigRegistrar.ResolveCliExecutablePath();
            if (!isDisconnect && subArgs.Contains("--all"))
            {
                int failures = 0;
                foreach (AiClientDetectionResult item in registrar.DetectAll().Where(d => d.Status != AiClientStatus.NotInstalled))
                {
                    AiClientOperationResult res = registrar.Connect(item.Client, cliPath);
                    if (res.Success)
                    {
                        Console.WriteLine($"Connected {item.Client.DisplayName}: {res.ConfigPath}");
                    }
                    else
                    {
                        Console.Error.WriteLine($"Failed to connect {item.Client.DisplayName}: {res.ErrorMessage}");
                        failures++;
                    }
                }
                return failures == 0 ? 0 : 1;
            }

            string targetId = subArgs[1];
            AiClientOperationResult result = isDisconnect
                ? registrar.Disconnect(targetId)
                : registrar.Connect(targetId, cliPath);

            if (!result.Success)
            {
                Console.Error.WriteLine(result.ErrorMessage ?? "Operation failed.");
                return 1;
            }

            Console.WriteLine(isDisconnect
                ? $"Disconnected '{result.ClientId}' ({result.ConfigPath}). Restart the AI app to apply."
                : $"Connected '{result.ClientId}' ({result.ConfigPath}). Restart the AI app to apply.");
            return 0;
        }
    }
}
