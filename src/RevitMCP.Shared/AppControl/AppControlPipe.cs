using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Activity;

namespace RevitMCP.Shared.AppControl
{
    public static class AppControlCommands
    {
        public const string Show = "show";
        public const string Activity = "activity";
        public const string DocumentClosed = "document_closed";
        public const string CheckUpdates = "check_updates";
        public const string InstallUpdate = "install_update";
    }

    public sealed class AppControlMessage
    {
        [JsonPropertyName("cmd")]
        public string Command { get; set; } = AppControlCommands.Show;

        [JsonPropertyName("tab")]
        public string? Tab { get; set; }

        [JsonPropertyName("processId")]
        public int? ProcessId { get; set; }

        [JsonPropertyName("documentKey")]
        public string? DocumentKey { get; set; }

        [JsonPropertyName("activity")]
        public ActivityEvent? Activity { get; set; }
    }

    /// <summary>
    /// Lightweight single-instance control & live-activity Named Pipe channel for RevitMCP.App.
    /// </summary>
    public static class AppControlPipe
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string GetPipeName(string? mcpName = null)
        {
            string name = string.IsNullOrWhiteSpace(mcpName)
                ? McpStorageContext.McpName
                : mcpName!.Trim();
            return $"{name}-App-Control";
        }

        public static bool TrySend(AppControlMessage message, string? pipeName = null, int timeoutMs = 100)
        {
            if (message == null) return false;
            string targetPipe = string.IsNullOrWhiteSpace(pipeName) ? GetPipeName() : pipeName!;
            try
            {
                using var client = new NamedPipeClientStream(".", targetPipe, PipeDirection.Out);
                client.Connect(Math.Max(10, timeoutMs));
                string payload = JsonSerializer.Serialize(message, JsonOptions) + "\n";
                byte[] bytes = Utf8NoBom.GetBytes(payload);
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void TrySendFireAndForget(AppControlMessage message, string? pipeName = null, int timeoutMs = 50)
        {
            if (message == null) return;
            string targetPipe = string.IsNullOrWhiteSpace(pipeName) ? GetPipeName() : pipeName!;
            ThreadPool.QueueUserWorkItem(_ => TrySend(message, targetPipe, timeoutMs));
        }
    }

    public sealed class AppControlPipeServer : IDisposable
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly string _pipeName;
        private readonly Action<AppControlMessage> _onMessage;
        private CancellationTokenSource? _cts;
        private Task? _loopTask;

        public AppControlPipeServer(Action<AppControlMessage> onMessage, string? pipeName = null)
        {
            _onMessage = onMessage ?? throw new ArgumentNullException(nameof(onMessage));
            _pipeName = string.IsNullOrWhiteSpace(pipeName) ? AppControlPipe.GetPipeName() : pipeName!;
        }

        public string PipeName => _pipeName;

        public void Start()
        {
            if (_cts != null) return;
            _cts = new CancellationTokenSource();
            NamedPipeServerStream? initialServer = null;
            try
            {
                initialServer = CreateServerStream();
            }
            catch
            {
                initialServer = null;
            }

            CancellationToken ct = _cts.Token;
            _loopTask = Task.Factory.StartNew(
                () => ListenLoopAsync(initialServer, ct),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
        }

        private NamedPipeServerStream CreateServerStream()
        {
            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.In,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }

        public void Stop()
        {
            if (_cts == null) return;
            try { _cts.Cancel(); } catch { }
            try { _loopTask?.Wait(TimeSpan.FromMilliseconds(300)); } catch { }
            _cts.Dispose();
            _cts = null;
            _loopTask = null;
        }

        public void Dispose()
        {
            Stop();
        }

        private async Task ListenLoopAsync(NamedPipeServerStream? initialServer, CancellationToken ct)
        {
            NamedPipeServerStream? pendingServer = initialServer;
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    if (pendingServer != null)
                    {
                        server = pendingServer;
                        pendingServer = null;
                    }
                    else
                    {
                        server = CreateServerStream();
                    }

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                    NamedPipeServerStream accepted = server;
                    server = null;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using (accepted)
                            using (var reader = new StreamReader(accepted, Utf8NoBom))
                            {
                                string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                                if (!string.IsNullOrWhiteSpace(line))
                                {
                                    var msg = JsonSerializer.Deserialize<AppControlMessage>(line!, JsonOptions);
                                    if (msg != null)
                                    {
                                        try { _onMessage(msg); } catch { }
                                    }
                                }
                            }
                        }
                        catch { }
                    }, CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch
                {
                    server?.Dispose();
                    if (!ct.IsCancellationRequested)
                    {
                        try { await Task.Delay(50, ct).ConfigureAwait(false); } catch { break; }
                    }
                }
            }
        }
    }
}
