using System;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Ipc.Handlers;
using RevitMCP.Plugin.Logging;
using RevitMCP.Plugin.UI;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;

namespace RevitMCP.Plugin.Ipc
{
    /// <summary>
    /// Asynchronous Named Pipe IPC server managing concurrent connections and request lifecycles,
    /// delegating protocol requests to <see cref="JsonRpcDispatcher"/>.
    /// </summary>
    public class NamedPipeIpcServer : IDisposable
    {
        private sealed class ActiveClientSession
        {
            public long Id { get; }
            public NamedPipeServerStream Stream { get; }
            public CancellationTokenSource Cts { get; }
            public Task? Task { get; set; }

            public ActiveClientSession(long id, NamedPipeServerStream stream, CancellationTokenSource cts)
            {
                Id = id;
                Stream = stream;
                Cts = cts;
            }
        }

        private static readonly JsonSerializerOptions RequestJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string _pipeName;
        private readonly AgentActivityDockablePane? _dockablePane;
        private readonly JsonRpcDispatcher _rpcDispatcher;
        private readonly ConcurrentDictionary<long, ActiveClientSession> _activeClients = new ConcurrentDictionary<long, ActiveClientSession>();

        private CancellationTokenSource? _cts;
        private Task? _serverTask;
        private NamedPipeServerStream? _listeningStream;
        private long _sessionSeq;
        private int _connectedClients;
        private int _stopped;

        public NamedPipeIpcServer(
            string pipeName,
            RevitTaskDispatcher dispatcher,
            AgentActivityDockablePane? dockablePane,
            Func<RevitSessionInfo> sessionInfoProvider)
        {
            _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
            _dockablePane = dockablePane;

            var context = new IpcContext(dispatcher, dockablePane, sessionInfoProvider);
            _rpcDispatcher = CreateDefaultDispatcher(context);
        }

        private static JsonRpcDispatcher CreateDefaultDispatcher(IpcContext context)
        {
            var dispatcher = new JsonRpcDispatcher(context.SessionInfoProvider);
            var commandRegistry = PluginCommandRegistry.CreateDefault();

            // Session
            dispatcher.Register(new PingIpcHandler(context));
            dispatcher.Register(new GetSessionInfoIpcHandler(context));

            // Scripting
            dispatcher.Register(new ScriptingIpcHandler(context, commandRegistry));

            // API introspection
            dispatcher.Register(new RevitApiLookupIpcHandler(context));

            // Modeling
            dispatcher.Register(new CreateElementsIpcHandler(context));
            dispatcher.Register(new TransformElementsIpcHandler(context));
            dispatcher.Register(new VisualOverrideIpcHandler(context));
            dispatcher.Register(new ManageParametersIpcHandler(context));
            dispatcher.Register(new ManageDimensionsIpcHandler(context));

            // Analysis & Query
            dispatcher.Register(new InspectSchemaIpcHandler(context));
            dispatcher.Register(new InspectFamilyIpcHandler(context));
            dispatcher.Register(new FamilyParametersIpcHandler(context));
            dispatcher.Register(new QueryElementsIpcHandler(context));
            dispatcher.Register(new SyncDbIpcHandler(context));
            dispatcher.Register(new ApplyChangesIpcHandler(context));
            dispatcher.Register(new LogActivityIpcHandler(context));
            dispatcher.Register(new InspectElementGeometryIpcHandler(context));
            dispatcher.Register(new CheckIntersectionsIpcHandler(context));
            dispatcher.Register(new ManageSelectionIpcHandler(context));

            // Document & View
            dispatcher.Register(new ManageDocumentsIpcHandler(context));
            dispatcher.Register(new ExportViewImageIpcHandler(context));
            dispatcher.Register(new ExportViewDxfIpcHandler(context));
            dispatcher.Register(new ExportScheduleIpcHandler(context));

            return dispatcher;
        }

        public void Start()
        {
            Interlocked.Exchange(ref _stopped, 0);
            _cts = new CancellationTokenSource();
            _serverTask = Task.Run(() => ServerLoopAsync(_cts.Token));
        }

        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 1)
            {
                return;
            }

            _cts?.Cancel();

            try
            {
                _listeningStream?.Dispose();
            }
            catch { }

            try
            {
                // Connect a dummy client to unblock WaitForConnectionAsync if waiting
                using var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut);
                client.Connect(200);
            }
            catch { }

            foreach (var session in _activeClients.Values.ToArray())
            {
                try { session.Cts.Cancel(); } catch { }
                try { session.Stream.Dispose(); } catch { }
            }

            try
            {
                _serverTask?.Wait(1000);
            }
            catch { }

            try
            {
                Task[] clientTasks = _activeClients.Values
                    .Select(s => s.Task)
                    .Where(t => t != null)
                    .Cast<Task>()
                    .ToArray();
                if (clientTasks.Length > 0)
                {
                    Task.WhenAll(clientTasks).Wait(1000);
                }
            }
            catch { }

            _activeClients.Clear();
            _rpcDispatcher.Dispose();
            _cts?.Dispose();
        }

        private async Task ServerLoopAsync(CancellationToken cancellationToken)
        {
            _dockablePane?.UpdatePipeStatus("Waiting for client");

            while (!cancellationToken.IsCancellationRequested)
            {
                NamedPipeServerStream? serverStream = null;
                bool handedOff = false;
                try
                {
                    serverStream = new NamedPipeServerStream(
                        _pipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    _listeningStream = serverStream;
                    await serverStream.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    _listeningStream = null;

                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }

                    long sessionId = Interlocked.Increment(ref _sessionSeq);
                    var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    var session = new ActiveClientSession(sessionId, serverStream, sessionCts);
                    _activeClients[sessionId] = session;
                    handedOff = true;

                    session.Task = Task.Run(() => RunClientSessionAsync(session), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AuditLogger.LogAction("Server", "IPC Server Loop Error", false, 0, ex.Message);
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    _listeningStream = null;
                    if (!handedOff && serverStream != null)
                    {
                        DisposePipeStream(serverStream);
                    }
                }
            }
        }

        private async Task RunClientSessionAsync(ActiveClientSession session)
        {
            int count = Interlocked.Increment(ref _connectedClients);
            if (count == 1)
            {
                _dockablePane?.UpdatePipeStatus("Client connected");
            }

            try
            {
                await HandleClientSessionAsync(session.Stream, session.Cts.Token).ConfigureAwait(false);
            }
            finally
            {
                _activeClients.TryRemove(session.Id, out _);
                session.Cts.Dispose();
                DisposePipeStream(session.Stream);

                if (Interlocked.Decrement(ref _connectedClients) <= 0)
                {
                    _dockablePane?.UpdatePipeStatus("Waiting for client");
                }
            }
        }

        private async Task HandleClientSessionAsync(NamedPipeServerStream pipeStream, CancellationToken cancellationToken)
        {
            var reader = new NdJsonStreamReader(pipeStream, RequestJsonOptions);
            var writer = new NdJsonStreamWriter(pipeStream);
            var activeRequests = new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
            var inflightTasks = new ConcurrentDictionary<long, Task>();
            long requestSeq = 0;

            try
            {
                while (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected)
                {
                    string? line = await reader.ReadRawLineAsync(cancellationToken).ConfigureAwait(false);
                    if (line == null)
                    {
                        break; // End of stream or disconnect
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonRpcRequest? request;
                    try
                    {
                        request = JsonSerializer.Deserialize<JsonRpcRequest>(line, RequestJsonOptions);
                    }
                    catch (Exception ex)
                    {
                        var parseErr = JsonRpcResponse.CreateError(null, JsonRpcErrorCodes.ParseError, $"Invalid JSON-RPC request: {ex.Message}");
                        await writer.WriteMessageAsync(parseErr, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (request == null)
                    {
                        continue;
                    }

                    if (string.Equals(request.Method, "cancel_request", StringComparison.OrdinalIgnoreCase))
                    {
                        string? cancelTargetId = ExtractCancelRequestId(request.Params);
                        bool canceled = false;
                        if (cancelTargetId != null && activeRequests.TryGetValue(cancelTargetId, out var targetCts))
                        {
                            try
                            {
                                targetCts.Cancel();
                                canceled = true;
                            }
                            catch { }
                        }

                        if (request.Id != null)
                        {
                            var resp = JsonRpcResponse.Success(request.Id, new { canceled, requestId = cancelTargetId });
                            await writer.WriteMessageAsync(resp, cancellationToken).ConfigureAwait(false);
                        }
                        continue;
                    }

                    string? reqKey = NormalizeRequestId(request.Id);
                    var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    if (reqKey != null)
                    {
                        activeRequests[reqKey] = reqCts;
                    }

                    long seq = Interlocked.Increment(ref requestSeq);
                    Task task = Task.Run(async () =>
                    {
                        try
                        {
                            var response = await _rpcDispatcher.DispatchAsync(request, reqCts.Token).ConfigureAwait(false);
                            if (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected && request.Id != null)
                            {
                                await writer.WriteMessageAsync(response, cancellationToken).ConfigureAwait(false);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            if (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected && request.Id != null)
                            {
                                try
                                {
                                    var cancelResp = JsonRpcResponse.CreateError(
                                        request.Id,
                                        JsonRpcErrorCodes.InternalError,
                                        "Request was canceled.");
                                    await writer.WriteMessageAsync(cancelResp, cancellationToken).ConfigureAwait(false);
                                }
                                catch { }
                            }
                        }
                        catch (Exception ex)
                        {
                            if (!cancellationToken.IsCancellationRequested && pipeStream.IsConnected)
                            {
                                try
                                {
                                    var errResp = JsonRpcResponse.CreateError(request.Id, JsonRpcErrorCodes.InternalError, ex.Message);
                                    await writer.WriteMessageAsync(errResp, cancellationToken).ConfigureAwait(false);
                                }
                                catch { }
                            }
                        }
                        finally
                        {
                            if (reqKey != null)
                            {
                                activeRequests.TryRemove(reqKey, out _);
                            }
                            reqCts.Dispose();
                            inflightTasks.TryRemove(seq, out _);
                        }
                    }, CancellationToken.None);

                    inflightTasks[seq] = task;
                }
            }
            catch (OperationCanceledException)
            {
                // Server or session shutting down
            }
            catch (ObjectDisposedException)
            {
                // Pipe disposed during shutdown
            }
            catch (Exception ex)
            {
                AuditLogger.LogAction("Server", "IPC Client Session Error", false, 0, ex.Message);
            }
            finally
            {
                foreach (var kvp in activeRequests)
                {
                    try { kvp.Value.Cancel(); } catch { }
                }

                Task[] remaining = inflightTasks.Values.ToArray();
                if (remaining.Length > 0)
                {
                    try
                    {
                        await Task.WhenAny(Task.WhenAll(remaining), Task.Delay(500)).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }

        private static string? NormalizeRequestId(object? id)
        {
            if (id == null) return null;
            return id.ToString();
        }

        private static string? ExtractCancelRequestId(object? parameters)
        {
            if (parameters == null) return null;
            if (parameters is JsonElement je && je.ValueKind == JsonValueKind.Object)
            {
                if (je.TryGetProperty("requestId", out var reqIdProp))
                {
                    return reqIdProp.ValueKind == JsonValueKind.Null ? null : reqIdProp.ToString();
                }
                if (je.TryGetProperty("id", out var idProp))
                {
                    return idProp.ValueKind == JsonValueKind.Null ? null : idProp.ToString();
                }
            }
            return null;
        }

        private static void DisposePipeStream(NamedPipeServerStream stream)
        {
            try
            {
                if (stream.IsConnected)
                {
                    stream.Disconnect();
                }
            }
            catch { }

            try
            {
                stream.Dispose();
            }
            catch { }
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
