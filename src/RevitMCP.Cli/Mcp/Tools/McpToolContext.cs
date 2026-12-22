using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Database;
using RevitMCP.Cli.Routing;
using RevitMCP.Cli.Scripting;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp.Tools
{
    public class McpToolContext
    {
        private readonly AsyncLocal<Func<double, string?, CancellationToken, Task>?> _progressReporter = new();

        public RevitSessionRouter Router { get; }
        public AgentKnowledgeManager KnowledgeManager { get; }
        public JsonSerializerOptions JsonOptions { get; }
        public ScriptScratchStore ScriptStore { get; }
        public ModelDbStore ModelDbStore { get; }

        public McpToolContext(
            RevitSessionRouter router,
            AgentKnowledgeManager knowledgeManager,
            JsonSerializerOptions jsonOptions,
            ScriptScratchStore? scriptStore = null,
            ModelDbStore? modelDbStore = null)
        {
            Router = router;
            KnowledgeManager = knowledgeManager;
            JsonOptions = jsonOptions;
            ScriptStore = scriptStore ?? new ScriptScratchStore();
            ModelDbStore = modelDbStore ?? new ModelDbStore();
        }

        public IDisposable PushProgressReporter(Func<double, string?, CancellationToken, Task>? reporter)
        {
            var previous = _progressReporter.Value;
            _progressReporter.Value = reporter;
            return new ProgressReporterScope(this, previous);
        }

        public Task ReportProgressAsync(double progress, string? message = null, CancellationToken cancellationToken = default)
        {
            var reporter = _progressReporter.Value;
            return reporter != null
                ? reporter(progress, message, cancellationToken)
                : Task.CompletedTask;
        }

        public JsonRpcResponse FormatMcpTextResult(object? idValue, string text, bool isError = false)
        {
            return JsonRpcResponse.Success(idValue, new
            {
                content = new[]
                {
                    new
                    {
                        type = "text",
                        text = text
                    }
                },
                isError = isError
            });
        }

        public JsonRpcResponse FormatMcpErrorResult(object? idValue, string errorMessage)
        {
            return FormatMcpTextResult(idValue, errorMessage, isError: true);
        }

        private sealed class ProgressReporterScope : IDisposable
        {
            private readonly McpToolContext _context;
            private readonly Func<double, string?, CancellationToken, Task>? _previous;
            private bool _disposed;

            public ProgressReporterScope(McpToolContext context, Func<double, string?, CancellationToken, Task>? previous)
            {
                _context = context;
                _previous = previous;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _context._progressReporter.Value = _previous;
            }
        }
    }
}
