using System;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Introspection;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Cli.Client
{
    public class RevitMcpClient : IDisposable
    {
        private static readonly JsonSerializerOptions ResponseJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private readonly string _pipeName;
        private readonly SemaphoreSlim _connectLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcResponse>> _pendingRequests = new(StringComparer.Ordinal);

        private NamedPipeClientStream? _pipeClient;
        private NdJsonStreamReader? _reader;
        private NdJsonStreamWriter? _writer;
        private CancellationTokenSource? _receiveCts;
        private Task? _receiveTask;
        private long _requestId;
        private bool _disposed;

        public RevitMcpClient(string pipeName)
        {
            _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        }

        public bool IsConnected =>
            !_disposed &&
            _pipeClient is { IsConnected: true } &&
            _writer != null &&
            _reader != null &&
            _receiveTask is { IsCompleted: false };

        public async Task ConnectAsync(int timeoutMs = 3000, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (IsConnected)
            {
                return;
            }

            await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (IsConnected)
                {
                    return;
                }

                ResetConnectionLocked();

                var pipeClient = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipeClient.ConnectAsync(timeoutMs, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    pipeClient.Dispose();
                    throw;
                }

                var reader = new NdJsonStreamReader(pipeClient, ResponseJsonOptions);
                var writer = new NdJsonStreamWriter(pipeClient);
                var receiveCts = new CancellationTokenSource();

                _pipeClient = pipeClient;
                _reader = reader;
                _writer = writer;
                _receiveCts = receiveCts;
                _receiveTask = Task.Run(() => ReceiveLoopAsync(receiveCts.Token, reader, pipeClient), CancellationToken.None);
            }
            finally
            {
                _connectLock.Release();
            }
        }

        public async Task<JsonRpcResponse> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            if (!IsConnected)
            {
                await ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
            }

            long id = Interlocked.Increment(ref _requestId);
            string idKey = id.ToString();
            var request = new JsonRpcRequest
            {
                Id = id,
                Method = method,
                Params = parameters
            };

            var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingRequests[idKey] = tcs;

            var writer = _writer;
            var pipe = _pipeClient;
            if (writer == null || pipe == null || !pipe.IsConnected)
            {
                _pendingRequests.TryRemove(idKey, out _);
                await ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
                writer = _writer ?? throw new InvalidOperationException("Failed to initialize IPC writer.");
                pipe = _pipeClient ?? throw new InvalidOperationException("Failed to initialize IPC pipe.");
                _pendingRequests[idKey] = tcs;
            }

            using CancellationTokenRegistration cancelReg = cancellationToken.Register(() =>
            {
                if (_pendingRequests.TryRemove(idKey, out var removed))
                {
                    removed.TrySetCanceled(cancellationToken);
                }

                _ = TrySendCancelRequestAsync(writer, pipe, idKey);
            });

            try
            {
                await writer.WriteMessageAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _pendingRequests.TryRemove(idKey, out _);
                throw;
            }
            catch (Exception ex)
            {
                _pendingRequests.TryRemove(idKey, out _);
                ResetIfSamePipe(pipe);
                throw new InvalidOperationException($"Failed to send IPC request '{method}': {ex.Message}", ex);
            }

            return await tcs.Task.ConfigureAwait(false);
        }

        private async Task ReceiveLoopAsync(CancellationToken ct, NdJsonStreamReader reader, NamedPipeClientStream pipe)
        {
            Exception? disconnectError = null;
            try
            {
                while (!ct.IsCancellationRequested && pipe.IsConnected)
                {
                    string? line = await reader.ReadRawLineAsync(ct).ConfigureAwait(false);
                    if (line == null)
                    {
                        disconnectError = new InvalidOperationException("Disconnected from Revit plugin.");
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    JsonRpcResponse? response;
                    try
                    {
                        response = JsonSerializer.Deserialize<JsonRpcResponse>(line, ResponseJsonOptions);
                    }
                    catch
                    {
                        continue;
                    }

                    if (response == null)
                    {
                        continue;
                    }

                    string? key = response.Id?.ToString();
                    if (key != null && _pendingRequests.TryRemove(key, out var tcs))
                    {
                        tcs.TrySetResult(response);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                disconnectError = new OperationCanceledException("Revit MCP client connection closed.");
            }
            catch (Exception ex)
            {
                disconnectError = new InvalidOperationException($"Disconnected from Revit plugin: {ex.Message}", ex);
            }
            finally
            {
                FailAllPending(disconnectError ?? new InvalidOperationException("Disconnected from Revit plugin."));
                ResetIfSamePipe(pipe);
            }
        }

        private void FailAllPending(Exception error)
        {
            foreach (var kvp in _pendingRequests)
            {
                if (_pendingRequests.TryRemove(kvp.Key, out var tcs))
                {
                    tcs.TrySetException(error);
                }
            }
        }

        private static async Task TrySendCancelRequestAsync(NdJsonStreamWriter writer, NamedPipeClientStream pipe, string requestId)
        {
            try
            {
                if (!pipe.IsConnected)
                {
                    return;
                }

                var cancelRequest = new JsonRpcRequest
                {
                    Id = null,
                    Method = "cancel_request",
                    Params = new { requestId }
                };

                await writer.WriteMessageAsync(cancelRequest, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cancellation notification; never fail caller on transport error.
            }
        }

        private void ResetIfSamePipe(NamedPipeClientStream pipe)
        {
            if (!_connectLock.Wait(0))
            {
                try { pipe.Dispose(); } catch { }
                return;
            }

            try
            {
                if (ReferenceEquals(_pipeClient, pipe))
                {
                    ResetConnectionLocked();
                }
                else
                {
                    try { pipe.Dispose(); } catch { }
                }
            }
            finally
            {
                _connectLock.Release();
            }
        }

        private void ResetConnectionLocked()
        {
            try { _receiveCts?.Cancel(); } catch { }
            try { _pipeClient?.Dispose(); } catch { }
            try { _receiveCts?.Dispose(); } catch { }

            _receiveCts = null;
            _receiveTask = null;
            _reader = null;
            _writer = null;
            _pipeClient = null;
        }

        public async Task<ExecuteScriptResult> ExecuteCSharpAsync(ExecuteScriptRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("execute_csharp", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                return new ExecuteScriptResult
                {
                    Success = false,
                    ErrorCode = response.Error.Code.ToString(),
                    ErrorMessage = response.Error.Message
                };
            }

            if (response.Result == null)
            {
                return new ExecuteScriptResult { Success = true };
            }

            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ExecuteScriptResult>(json) ?? new ExecuteScriptResult { Success = true };
        }

        public async Task<InspectSchemaResult> InspectSchemaAsync(InspectSchemaRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("inspect_schema", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"inspect_schema failed: {response.Error.Message}");
            }

            if (response.Result == null) return new InspectSchemaResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<InspectSchemaResult>(json) ?? new InspectSchemaResult();
        }

        public async Task<InspectFamilyResult> InspectFamilyAsync(InspectFamilyRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("inspect_family", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"inspect_family failed: {response.Error.Message}");
            }

            if (response.Result == null) return new InspectFamilyResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<InspectFamilyResult>(json) ?? new InspectFamilyResult();
        }

        public async Task<FamilyParametersResult> FamilyParametersAsync(FamilyParametersRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("family_parameters", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"family_parameters failed: {response.Error.Message}");
            }

            if (response.Result == null) return new FamilyParametersResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<FamilyParametersResult>(json) ?? new FamilyParametersResult();
        }

        public async Task<QueryElementsResult> QueryElementsAsync(QueryElementsRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("query_elements", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"query_elements failed: {response.Error.Message}");
            }

            if (response.Result == null) return new QueryElementsResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<QueryElementsResult>(json) ?? new QueryElementsResult();
        }

        public async Task<ManageParametersResult> ManageParametersAsync(ManageParametersRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("manage_parameters", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"manage_parameters failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ManageParametersResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ManageParametersResult>(json) ?? new ManageParametersResult();
        }

        public async Task<ManageDocumentsResult> ManageDocumentsAsync(ManageDocumentsRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("manage_documents", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"manage_documents failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ManageDocumentsResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ManageDocumentsResult>(json) ?? new ManageDocumentsResult();
        }

        public async Task<ExportViewImageResult> ExportViewImageAsync(ExportViewImageRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("export_view_image", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"export_view_image failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ExportViewImageResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ExportViewImageResult>(json) ?? new ExportViewImageResult();
        }

        public async Task<ExportViewDxfResult> ExportViewDxfAsync(ExportViewDxfRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("export_view_dxf", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"export_view_dxf failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ExportViewDxfResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ExportViewDxfResult>(json) ?? new ExportViewDxfResult();
        }

        public async Task<TransformElementsResult> TransformElementsAsync(TransformElementsRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("transform_elements", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"transform_elements failed: {response.Error.Message}");
            }

            if (response.Result == null) return new TransformElementsResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<TransformElementsResult>(json) ?? new TransformElementsResult();
        }

        public async Task<CreateElementsResult> CreateElementsAsync(CreateElementsRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("create_elements", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"create_elements failed: {response.Error.Message}");
            }

            if (response.Result == null) return new CreateElementsResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<CreateElementsResult>(json) ?? new CreateElementsResult();
        }

        public async Task<CheckIntersectionsResult> CheckIntersectionsAsync(CheckIntersectionsRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("check_intersections", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"check_intersections failed: {response.Error.Message}");
            }

            if (response.Result == null) return new CheckIntersectionsResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<CheckIntersectionsResult>(json) ?? new CheckIntersectionsResult();
        }

        public async Task<ManageSelectionResult> ManageSelectionAsync(ManageSelectionRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("manage_selection", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"manage_selection failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ManageSelectionResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ManageSelectionResult>(json) ?? new ManageSelectionResult();
        }

        public async Task<InspectElementGeometryResult> InspectElementGeometryAsync(InspectElementGeometryRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("inspect_element_geometry", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"inspect_element_geometry failed: {response.Error.Message}");
            }

            if (response.Result == null) return new InspectElementGeometryResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<InspectElementGeometryResult>(json) ?? new InspectElementGeometryResult();
        }

        public async Task<VisualOverrideResult> VisualOverrideAsync(VisualOverrideRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("visual_override", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"visual_override failed: {response.Error.Message}");
            }

            if (response.Result == null) return new VisualOverrideResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<VisualOverrideResult>(json) ?? new VisualOverrideResult();
        }

        public async Task<ExportScheduleResult> ExportScheduleAsync(ExportScheduleRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("export_schedule", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"export_schedule failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ExportScheduleResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ExportScheduleResult>(json) ?? new ExportScheduleResult();
        }

        public async Task<ApiLookupResult> RevitApiLookupAsync(ApiLookupRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("revit_api_lookup", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"revit_api_lookup failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ApiLookupResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ApiLookupResult>(json, ResponseJsonOptions)
                ?? new ApiLookupResult();
        }

        public async Task<ManageDimensionsResult> ManageDimensionsAsync(ManageDimensionsRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("manage_dimensions", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                throw new InvalidOperationException($"manage_dimensions failed: {response.Error.Message}");
            }

            if (response.Result == null) return new ManageDimensionsResult();
            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ManageDimensionsResult>(json, ResponseJsonOptions)
                ?? new ManageDimensionsResult();
        }

        public async Task<SyncDbPluginResult> SyncDbAsync(SyncDbRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("sync_db", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                return new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = response.Error.Code.ToString(),
                    ErrorMessage = response.Error.Message
                };
            }

            if (response.Result == null)
            {
                return new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = "EMPTY_RESPONSE",
                    ErrorMessage = "sync_db returned an empty response from Revit."
                };
            }

            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<SyncDbPluginResult>(json, ResponseJsonOptions)
                ?? new SyncDbPluginResult
                {
                    Success = false,
                    ErrorCode = "DESERIALIZE_FAILED",
                    ErrorMessage = "Failed to deserialize sync_db response."
                };
        }

        public async Task<ApplyChangesPluginResult> ApplyChangesAsync(ApplyChangesPluginRequest request, CancellationToken cancellationToken = default)
        {
            var response = await SendRequestAsync("apply_changes", request, cancellationToken).ConfigureAwait(false);
            if (response.Error != null)
            {
                return new ApplyChangesPluginResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = response.Error.Code.ToString(),
                    ErrorMessage = response.Error.Message,
                    DryRun = request.DryRun
                };
            }

            if (response.Result == null)
            {
                return new ApplyChangesPluginResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = "EMPTY_RESPONSE",
                    ErrorMessage = "apply_changes returned an empty response from Revit.",
                    DryRun = request.DryRun
                };
            }

            string json = JsonSerializer.Serialize(response.Result);
            return JsonSerializer.Deserialize<ApplyChangesPluginResult>(json, ResponseJsonOptions)
                ?? new ApplyChangesPluginResult
                {
                    Success = false,
                    Status = "error",
                    ErrorCode = "DESERIALIZE_FAILED",
                    ErrorMessage = "Failed to deserialize apply_changes response.",
                    DryRun = request.DryRun
                };
        }

        public async Task LogActivityAsync(LogActivityRequest request, CancellationToken cancellationToken = default)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(400);
                await SendRequestAsync("log_activity", request, cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort activity pane reporting; never fail or block local SQL tools.
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            FailAllPending(new ObjectDisposedException(nameof(RevitMcpClient)));

            if (_connectLock.Wait(200))
            {
                try
                {
                    ResetConnectionLocked();
                }
                finally
                {
                    _connectLock.Release();
                }
            }
            else
            {
                try { _receiveCts?.Cancel(); } catch { }
                try { _pipeClient?.Dispose(); } catch { }
            }

            _connectLock.Dispose();
        }
    }
}
