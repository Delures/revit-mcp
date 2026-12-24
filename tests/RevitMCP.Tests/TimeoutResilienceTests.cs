using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Cli.Mcp;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.Protocol;
using Xunit;

namespace RevitMCP.Tests
{
    public class TimeoutResilienceTests
    {
        private sealed class FakeTool : IMcpTool
        {
            private readonly Func<McpToolContext, object?, JsonNode?, CancellationToken, Task<JsonRpcResponse>> _handler;

            public FakeTool(string name, Func<McpToolContext, object?, JsonNode?, CancellationToken, Task<JsonRpcResponse>> handler)
            {
                Name = name;
                _handler = handler;
            }

            public string Name { get; }
            public string Description => $"Fake tool {Name}";
            public object InputSchema => new { type = "object", properties = new { } };

            public Task<JsonRpcResponse> ExecuteAsync(McpToolContext context, object? idValue, JsonNode? arguments, CancellationToken cancellationToken)
            {
                return _handler(context, idValue, arguments, cancellationToken);
            }
        }

        private sealed class BlockingLineReader : TextReader
        {
            private readonly BlockingCollection<string?> _lines = new();

            public void PushLine(string line) => _lines.Add(line);
            public void Complete() => _lines.CompleteAdding();

            public override Task<string?> ReadLineAsync()
            {
                return Task.Run(() => _lines.TryTake(out string? line, Timeout.Infinite) ? line : null);
            }

            public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
            {
                return new ValueTask<string?>(Task.Run(() =>
                {
                    try
                    {
                        return _lines.TryTake(out string? line, Timeout.Infinite, cancellationToken) ? line : null;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        return null;
                    }
                }, CancellationToken.None));
            }
        }

        private sealed class RecordingLineWriter : TextWriter
        {
            private readonly ConcurrentQueue<string> _lines = new();
            private readonly SemaphoreSlim _signal = new(0);

            public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;

            public override Task WriteLineAsync(string? value)
            {
                if (value != null)
                {
                    _lines.Enqueue(value);
                    _signal.Release();
                }
                return Task.CompletedTask;
            }

            public override Task FlushAsync() => Task.CompletedTask;

            public async Task<JsonNode> ReadNextJsonAsync(TimeSpan timeout)
            {
                if (!await _signal.WaitAsync(timeout).ConfigureAwait(false))
                {
                    throw new TimeoutException($"Timed out after {timeout.TotalSeconds}s waiting for MCP stdout line.");
                }

                Assert.True(_lines.TryDequeue(out string? raw));
                return JsonNode.Parse(raw!)!;
            }

            public List<JsonNode> DrainAll()
            {
                var list = new List<JsonNode>();
                while (_lines.TryDequeue(out string? raw))
                {
                    list.Add(JsonNode.Parse(raw)!);
                }
                return list;
            }
        }

        private static McpToolContext CreateCliContext(string tempDir) => new(
            new RevitSessionRouter(),
            new AgentKnowledgeManager(tempDir),
            new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true
            });

        // =====================================================================
        // Level 1: QueuedTaskDispatcher (RevitTaskDispatcher core)
        // =====================================================================

        [Fact]
        public async Task QueuedTaskDispatcher_AcquireTimeout_ThrowsRevitUiBusy_AndSkipsPhantomExecution()
        {
            var dispatcher = new QueuedTaskDispatcher<string>(
                () => TaskPumpRaiseResult.Accepted,
                defaultAcquireTimeout: TimeSpan.FromMilliseconds(80));

            bool executed = false;
            Task<object?> task = dispatcher.DispatchAsync(
                _ =>
                {
                    executed = true;
                    return "should_not_run";
                },
                actionSummary: "slow start action");

            var ex = await Assert.ThrowsAsync<RevitUiBusyException>(async () => await task);
            Assert.Contains("slow start action", ex.Message);
            Assert.False(executed);

            // Simulate Revit becoming idle much later: timed-out task must NOT execute ("no phantom execution").
            dispatcher.Execute("fake-app");
            Assert.False(executed);
        }

        [Fact]
        public async Task QueuedTaskDispatcher_CancellationBeforeStart_Cancels_AndSkipsPhantomExecution()
        {
            var dispatcher = new QueuedTaskDispatcher<string>(
                () => TaskPumpRaiseResult.Accepted,
                defaultAcquireTimeout: TimeSpan.FromSeconds(10));

            using var cts = new CancellationTokenSource();
            bool executed = false;

            Task<object?> task = dispatcher.DispatchAsync(
                _ =>
                {
                    executed = true;
                    return "never";
                },
                actionSummary: "canceled action",
                cancellationToken: cts.Token);

            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await task);
            Assert.False(executed);

            dispatcher.Execute("fake-app");
            Assert.False(executed);
        }

        [Fact]
        public async Task QueuedTaskDispatcher_DeniedRaise_ImmediatelyFailsWithRevitUiBusy_AndSkipsExecution()
        {
            var dispatcher = new QueuedTaskDispatcher<string>(
                () => TaskPumpRaiseResult.Denied,
                defaultAcquireTimeout: TimeSpan.FromSeconds(10));

            bool executed = false;
            Task<object?> task = dispatcher.DispatchAsync(
                _ =>
                {
                    executed = true;
                    return "never";
                },
                actionSummary: "denied action");

            await Assert.ThrowsAsync<RevitUiBusyException>(async () => await task);
            dispatcher.Execute("fake-app");
            Assert.False(executed);
        }

        [Fact]
        public async Task QueuedTaskDispatcher_TracksIsExecutingAndCurrentSummary_DuringExecution()
        {
            var dispatcher = new QueuedTaskDispatcher<string>(
                () => TaskPumpRaiseResult.Accepted,
                defaultAcquireTimeout: TimeSpan.FromSeconds(5));

            Assert.False(dispatcher.IsExecuting);
            Assert.Null(dispatcher.CurrentActionSummary);

            bool observedExecuting = false;
            string? observedSummary = null;

            Task<object?> task = dispatcher.DispatchAsync(
                _ =>
                {
                    observedExecuting = dispatcher.IsExecuting;
                    observedSummary = dispatcher.CurrentActionSummary;
                    return 42;
                },
                actionSummary: "Create Walls");

            dispatcher.Execute("fake-app");

            object? result = await task;
            Assert.Equal(42, result);
            Assert.True(observedExecuting);
            Assert.Equal("Create Walls", observedSummary);
            Assert.False(dispatcher.IsExecuting);
            Assert.Null(dispatcher.CurrentActionSummary);
        }

        [Fact]
        public void QueuedTask_TryMarkStartedVsTryCancel_IsMutuallyExclusive()
        {
            var task = new QueuedTask<string>();
            Assert.True(task.IsPending);

            Assert.True(task.TryMarkStarted());
            Assert.True(task.IsStarted);
            Assert.False(task.IsCanceled);
            Assert.False(task.TryCancel());

            var task2 = new QueuedTask<string>();
            Assert.True(task2.TryCancel());
            Assert.True(task2.IsCanceled);
            Assert.False(task2.TryMarkStarted());
        }

        // =====================================================================
        // Level 2: RevitMcpClient concurrent demultiplexing, cancel, reconnect
        // =====================================================================

        [Fact]
        public async Task RevitMcpClient_DemultiplexesConcurrentResponses_AndHandlesCancellation()
        {
            string pipeName = "RevitMCP-Test-" + Guid.NewGuid().ToString("N");
            var cancelReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var hangReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            using var serverCts = new CancellationTokenSource();
            var server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);

            Task serverTask = Task.Run(async () =>
            {
                using (server)
                {
                    await server.WaitForConnectionAsync(serverCts.Token).ConfigureAwait(false);
                    var reader = new NdJsonStreamReader(server);
                    var writer = new NdJsonStreamWriter(server);

                    while (!serverCts.IsCancellationRequested && server.IsConnected)
                    {
                        string? line = await reader.ReadRawLineAsync(serverCts.Token).ConfigureAwait(false);
                        if (line == null) break;

                        var req = JsonSerializer.Deserialize<JsonRpcRequest>(line);
                        if (req == null) continue;

                        if (req.Method == "cancel_request")
                        {
                            var je = (JsonElement)req.Params!;
                            cancelReceived.TrySetResult(je.GetProperty("requestId").GetString()!);
                            continue;
                        }

                        _ = Task.Run(async () =>
                        {
                            if (req.Method == "slow")
                            {
                                await slowGate.Task.ConfigureAwait(false);
                                await writer.WriteMessageAsync(JsonRpcResponse.Success(req.Id, "slow-ok"), CancellationToken.None).ConfigureAwait(false);
                            }
                            else if (req.Method == "fast")
                            {
                                await writer.WriteMessageAsync(JsonRpcResponse.Success(req.Id, "fast-ok"), CancellationToken.None).ConfigureAwait(false);
                            }
                            else if (req.Method == "hang")
                            {
                                hangReceived.TrySetResult(true);
                                // Never completes unless canceled
                                await Task.Delay(Timeout.Infinite, serverCts.Token).ConfigureAwait(false);
                            }
                        });
                    }
                }
            });

            using var client = new RevitMcpClient(pipeName);
            await client.ConnectAsync(10000);

            // 1. Start slow, then fast -> fast must finish before slowGate opens!
            Task<JsonRpcResponse> slowTask = client.SendRequestAsync("slow", null);
            Task<JsonRpcResponse> fastTask = client.SendRequestAsync("fast", null);

            JsonRpcResponse fastResp = await fastTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("fast-ok", fastResp.Result?.ToString());
            Assert.False(slowTask.IsCompleted);

            // 2. Cancel an in-flight request -> caller gets canceled, server gets cancel_request, pipe stays healthy!
            using var hangCts = new CancellationTokenSource();
            Task<JsonRpcResponse> hangTask = client.SendRequestAsync("hang", null, hangCts.Token);
            await hangReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            hangCts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await hangTask);
            string canceledId = await cancelReceived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(string.IsNullOrEmpty(canceledId));

            // 3. Unblock slowTask and verify it still returns cleanly on the same pipe
            slowGate.TrySetResult(true);
            JsonRpcResponse slowResp = await slowTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("slow-ok", slowResp.Result?.ToString());

            serverCts.Cancel();
            try { await serverTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        }

        [Fact]
        public async Task RevitMcpClient_PipeDisconnect_FailsPendingRequests_AndAllowsCleanReconnect()
        {
            string pipeName = "RevitMCP-Test-Reconn-" + Guid.NewGuid().ToString("N");
            var firstAccepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dropFirstServer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Server 1 accepts request and drops pipe without responding
            var s1 = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Task server1 = Task.Run(async () =>
            {
                using (s1)
                {
                    await s1.WaitForConnectionAsync().ConfigureAwait(false);
                    var reader = new NdJsonStreamReader(s1);
                    await reader.ReadRawLineAsync().ConfigureAwait(false);
                    firstAccepted.TrySetResult(true);
                    await dropFirstServer.Task.ConfigureAwait(false);
                }
            });

            using var client = new RevitMcpClient(pipeName);
            await client.ConnectAsync(10000);

            Task<JsonRpcResponse> pendingTask = client.SendRequestAsync("ping", null);
            await firstAccepted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            dropFirstServer.TrySetResult(true);
            await server1.WaitAsync(TimeSpan.FromSeconds(10));

            await Assert.ThrowsAsync<InvalidOperationException>(async () => await pendingTask.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.False(client.IsConnected);

            // Server 2 comes up -> same client reconnects cleanly!
            var s2 = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Task server2 = Task.Run(async () =>
            {
                using (s2)
                {
                    await s2.WaitForConnectionAsync().ConfigureAwait(false);
                    var reader = new NdJsonStreamReader(s2);
                    var writer = new NdJsonStreamWriter(s2);
                    string? line = await reader.ReadRawLineAsync().ConfigureAwait(false);
                    var req = JsonSerializer.Deserialize<JsonRpcRequest>(line!);
                    await writer.WriteMessageAsync(JsonRpcResponse.Success(req!.Id, "reconnected")).ConfigureAwait(false);
                }
            });

            JsonRpcResponse resp2 = await client.SendRequestAsync("ping", null).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("reconnected", resp2.Result?.ToString());
            await server2.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // =====================================================================
        // Level 2 & 3: McpServer non-blocking stdin, cancel, progress, and jobs
        // =====================================================================

        [Fact]
        public async Task McpServer_NonBlockingReadLoop_AndProgressAndCancellation()
        {
            var slowStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var slowRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancellableStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var registry = new McpToolRegistry();
            registry.Register(new FakeTool("slow_progress", async (_, id, _, ct) =>
            {
                slowStarted.TrySetResult(true);
                await slowRelease.Task.WaitAsync(ct).ConfigureAwait(false);
                return JsonRpcResponse.Success(id, new { content = new[] { new { type = "text", text = "done" } }, isError = false });
            }));
            registry.Register(new FakeTool("cancellable", async (_, id, _, ct) =>
            {
                cancellableStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                    return JsonRpcResponse.Success(id, new { content = new[] { new { type = "text", text = "finished" } }, isError = false });
                }
                catch (OperationCanceledException)
                {
                    cancelObserved.TrySetResult(true);
                    throw;
                }
            }));

            var server = new McpServer(
                McpToolProfile.Code,
                registry,
                syncToolThreshold: TimeSpan.FromSeconds(25),
                progressInterval: TimeSpan.FromMilliseconds(40));

            var reader = new BlockingLineReader();
            var writer = new RecordingLineWriter();
            using var runCts = new CancellationTokenSource();

            Task runTask = server.RunAsync(reader, writer, runCts.Token);

            // 1. Start slow tool with progressToken
            reader.PushLine("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"slow_progress","arguments":{},"_meta":{"progressToken":"tok-99"}}}""");
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));

            // 2. While slow_progress is running, ping must respond immediately (non-blocking stdin)!
            reader.PushLine("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");

            JsonNode? pingMsg = null;
            var progressMsgs = new List<JsonNode>();
            DateTime waitDeadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < waitDeadline && (pingMsg == null || progressMsgs.Count == 0))
            {
                JsonNode msg = await writer.ReadNextJsonAsync(TimeSpan.FromSeconds(10));
                if (msg["method"]?.GetValue<string>() == "notifications/progress")
                {
                    progressMsgs.Add(msg);
                }
                else if (msg["id"]?.GetValue<long>() == 2)
                {
                    pingMsg = msg;
                }
            }

            Assert.NotNull(pingMsg);
            Assert.NotEmpty(progressMsgs);
            Assert.Equal("tok-99", progressMsgs[0]["params"]!["progressToken"]!.GetValue<string>());

            // 3. Release slow_progress and verify final result arrives
            slowRelease.TrySetResult(true);
            JsonNode? slowResp = null;
            while (slowResp == null)
            {
                JsonNode msg = await writer.ReadNextJsonAsync(TimeSpan.FromSeconds(15));
                if (msg["id"]?.GetValue<long>() == 1)
                {
                    slowResp = msg;
                }
            }
            Assert.Equal("done", slowResp["result"]!["content"]![0]!["text"]!.GetValue<string>());

            // 4. Test notifications/cancelled cancels in-flight tool
            reader.PushLine("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"cancellable","arguments":{}}}""");
            await cancellableStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            reader.PushLine("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":3,"reason":"User canceled"}}""");

            bool wasCanceled = await cancelObserved.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(wasCanceled);

            reader.Complete();
            await runTask.WaitAsync(TimeSpan.FromSeconds(15));
        }

        // =====================================================================
        // Level 3: McpJobManager + get_job_status + cancel_job
        // =====================================================================

        [Fact]
        public async Task McpJobManager_FastCallReturnsDirectly_SlowCallPromotesToBackgroundJob()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-jobtest-" + Guid.NewGuid().ToString("N"));
            try
            {
                var context = CreateCliContext(tempDir);
                var jobManager = new McpJobManager(TimeSpan.FromMilliseconds(80));
                var getStatus = new GetJobStatusTool(jobManager);
                var cancelJob = new CancelJobTool(jobManager);

                // 1. Fast call returns directly without creating a lingering job
                JsonRpcResponse fastResp = await jobManager.RunWithThresholdAsync(
                    "fast_tool",
                    10,
                    context,
                    _ => Task.FromResult(context.FormatMcpTextResult(10, "fast-result")),
                    CancellationToken.None);

                JsonNode fastNode = JsonNode.Parse(JsonSerializer.Serialize(fastResp.Result))!;
                Assert.Equal("fast-result", fastNode["content"]![0]!["text"]!.GetValue<string>());
                Assert.Equal(0, jobManager.ActiveAndRetainedCount);

                // 2. Slow call exceeds 80ms -> returns running + jobId while work keeps running
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                JsonRpcResponse slowInitResp = await jobManager.RunWithThresholdAsync(
                    "long_tool",
                    11,
                    context,
                    async ct =>
                    {
                        await gate.Task.WaitAsync(ct).ConfigureAwait(false);
                        return context.FormatMcpTextResult(11, "final-background-result");
                    },
                    CancellationToken.None);

                JsonNode runningWrapper = JsonNode.Parse(JsonSerializer.Serialize(slowInitResp.Result))!;
                JsonNode runningBody = JsonNode.Parse(runningWrapper["content"]![0]!["text"]!.GetValue<string>())!;
                Assert.Equal("running", runningBody["status"]!.GetValue<string>());
                Assert.Equal("long_tool", runningBody["toolName"]!.GetValue<string>());
                string jobId = runningBody["jobId"]!.GetValue<string>();
                Assert.False(string.IsNullOrWhiteSpace(jobId));
                Assert.Contains("get_job_status", runningBody["hint"]!.GetValue<string>());

                // 3. Poll with waitSeconds=0 while still running -> returns running
                JsonRpcResponse pollRunning = await getStatus.ExecuteAsync(
                    context,
                    12,
                    JsonNode.Parse($$"""{"jobId":"{{jobId}}","waitSeconds":0}"""),
                    CancellationToken.None);

                JsonNode pollRunningBody = JsonNode.Parse(
                    JsonNode.Parse(JsonSerializer.Serialize(pollRunning.Result))!["content"]![0]!["text"]!.GetValue<string>())!;
                Assert.Equal("running", pollRunningBody["status"]!.GetValue<string>());

                // 4. Complete background work and poll -> returns final result!
                gate.TrySetResult(true);
                JsonRpcResponse pollDone = await getStatus.ExecuteAsync(
                    context,
                    13,
                    JsonNode.Parse($$"""{"jobId":"{{jobId}}","waitSeconds":5}"""),
                    CancellationToken.None);

                JsonNode pollDoneWrapper = JsonNode.Parse(JsonSerializer.Serialize(pollDone.Result))!;
                Assert.Equal("final-background-result", pollDoneWrapper["content"]![0]!["text"]!.GetValue<string>());

                // 5. Start another slow job and cancel it via cancel_job
                var canceledObserved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                JsonRpcResponse job2Resp = await jobManager.RunWithThresholdAsync(
                    "cancel_me",
                    14,
                    context,
                    async ct =>
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
                            return context.FormatMcpTextResult(14, "never");
                        }
                        catch (OperationCanceledException)
                        {
                            canceledObserved.TrySetResult(true);
                            throw;
                        }
                    },
                    CancellationToken.None);

                string jobId2 = JsonNode.Parse(
                    JsonNode.Parse(JsonSerializer.Serialize(job2Resp.Result))!["content"]![0]!["text"]!.GetValue<string>())!["jobId"]!.GetValue<string>();

                JsonRpcResponse cancelResp = await cancelJob.ExecuteAsync(
                    context,
                    15,
                    JsonNode.Parse($$"""{"jobId":"{{jobId2}}"}"""),
                    CancellationToken.None);

                JsonNode cancelBody = JsonNode.Parse(
                    JsonNode.Parse(JsonSerializer.Serialize(cancelResp.Result))!["content"]![0]!["text"]!.GetValue<string>())!;
                Assert.True(cancelBody["canceled"]!.GetValue<bool>());
                Assert.Equal("canceled", cancelBody["status"]!.GetValue<string>());
                Assert.True(await canceledObserved.Task.WaitAsync(TimeSpan.FromSeconds(15)));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Registry_JobTools_AreLocalOnly_AndVisibleInBothProfiles()
        {
            var registry = McpToolRegistry.CreateDefault();

            Assert.Null(registry.GetToolSchema("get_job_status")!["inputSchema"]!["properties"]!["processId"]);
            Assert.Null(registry.GetToolSchema("cancel_job")!["inputSchema"]!["properties"]!["processId"]);

            var codeNames = registry.GetToolsListSchema(McpToolProfile.Code)
                .Select(s => JsonNode.Parse(JsonSerializer.Serialize(s))!["name"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var fullNames = registry.GetToolsListSchema(McpToolProfile.Full)
                .Select(s => JsonNode.Parse(JsonSerializer.Serialize(s))!["name"]!.GetValue<string>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            Assert.Contains("get_job_status", codeNames);
            Assert.Contains("cancel_job", codeNames);
            Assert.Contains("get_job_status", fullNames);
            Assert.Contains("cancel_job", fullNames);
        }
    }
}
