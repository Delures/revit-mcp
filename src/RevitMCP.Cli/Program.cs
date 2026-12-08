using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Updates;
using RevitMCP.Shared;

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
            bool update = false;
            bool install = false;
            bool waitForRevit = false;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i].ToLowerInvariant();
                if (arg == "--version" || arg == "-v")
                {
                    Console.WriteLine($"Revit MCP Server v{Mcp.VersionInfo.Current}");
                    return 0;
                }

                if (arg == "--help" || arg == "-h")
                {
                    Console.WriteLine("Revit MCP CLI Server");
                    Console.WriteLine("Usage: RevitMCP.Cli [options]");
                    Console.WriteLine();
                    Console.WriteLine("Options:");
                    Console.WriteLine("  --mcp-name, --name <name>  Override MCP instance name (default: RevitMCP)");
                    Console.WriteLine("  --update, --check-update  Check GitHub for a newer release and exit");
                    Console.WriteLine("  --install                 With --update: download, verify and run the installer");
                    Console.WriteLine("  --wait                    With --update --install: wait for Revit to close");
                    Console.WriteLine("  --version, -v             Show version information");
                    Console.WriteLine("  --help, -h                Show help");
                    Console.WriteLine();
                    Console.WriteLine("By default, starts the MCP stdio server to connect AI clients to running Revit instances.");
                    Console.WriteLine();
                    Console.WriteLine("Update exit codes: 0 up to date or installer started, 1 error,");
                    Console.WriteLine("2 update available (check only), 3 Revit is running (use --wait).");
                    return 0;
                }

                if ((arg == "--mcp-name" || arg == "--name") && i + 1 < args.Length)
                {
                    mcpName = args[++i];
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

            McpStorageContext.Initialize(mcpName);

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

            var server = new McpServer();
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
    }
}
