using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Dialogs;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Shared.Protocol;

namespace RevitMCP.Cli.Mcp
{
    public enum McpJobStatus
    {
        Running = 0,
        Completed = 1,
        Canceled = 2,
        Failed = 3
    }

    public sealed class McpJobEntry
    {
        private readonly CancellationTokenSource _cts;
        private int _status = (int)McpJobStatus.Running;
        private Task? _executionTask;

        public string JobId { get; }
        public string ToolName { get; }
        public int? TargetProcessId { get; }
        public long TargetMainWindowHandle { get; }
        public DateTime StartedAtUtc { get; } = DateTime.UtcNow;
        public DateTime? CompletedAtUtc { get; private set; }
        public JsonRpcResponse? ResultResponse { get; private set; }
        public string? ErrorMessage { get; private set; }

        public McpJobStatus Status => (McpJobStatus)Volatile.Read(ref _status);
        public bool IsCompleted => Status != McpJobStatus.Running;
        public Task CompletionTask => _executionTask ?? Task.CompletedTask;

        public TimeSpan Elapsed => (CompletedAtUtc ?? DateTime.UtcNow) - StartedAtUtc;

        public string StatusString => Status switch
        {
            McpJobStatus.Running => "running",
            McpJobStatus.Completed => "completed",
            McpJobStatus.Canceled => "canceled",
            McpJobStatus.Failed => "failed",
            _ => "unknown"
        };

        public McpJobEntry(
            string jobId,
            string toolName,
            CancellationTokenSource cts,
            int? targetProcessId = null,
            long targetMainWindowHandle = 0)
        {
            JobId = jobId;
            ToolName = toolName;
            _cts = cts;
            TargetProcessId = targetProcessId;
            TargetMainWindowHandle = targetMainWindowHandle;
        }

        internal void Start(Func<CancellationToken, Task<JsonRpcResponse>> work)
        {
            _executionTask = Task.Run(async () =>
            {
                try
                {
                    var response = await work(_cts.Token).ConfigureAwait(false);
                    if (_cts.IsCancellationRequested)
                    {
                        Interlocked.CompareExchange(ref _status, (int)McpJobStatus.Canceled, (int)McpJobStatus.Running);
                    }
                    else
                    {
                        ResultResponse = response;
                        Interlocked.CompareExchange(ref _status, (int)McpJobStatus.Completed, (int)McpJobStatus.Running);
                    }
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    Interlocked.CompareExchange(ref _status, (int)McpJobStatus.Canceled, (int)McpJobStatus.Running);
                }
                catch (Exception ex)
                {
                    ErrorMessage = $"Tool '{ToolName}' execution failed: {ex.Message}";
                    Interlocked.CompareExchange(ref _status, (int)McpJobStatus.Failed, (int)McpJobStatus.Running);
                }
                finally
                {
                    CompletedAtUtc = DateTime.UtcNow;
                    try { _cts.Dispose(); } catch { }
                }
            }, CancellationToken.None);
        }

        public bool Cancel()
        {
            if (IsCompleted)
            {
                return false;
            }

            try
            {
                _cts.Cancel();
            }
            catch { }

            return Interlocked.CompareExchange(ref _status, (int)McpJobStatus.Canceled, (int)McpJobStatus.Running) == (int)McpJobStatus.Running
                || Status == McpJobStatus.Canceled;
        }

        public async Task<bool> WaitForCompletionAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (CompletionTask.IsCompleted)
            {
                return true;
            }

            if (timeout <= TimeSpan.Zero)
            {
                return false;
            }

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delayTask = Task.Delay(timeout, delayCts.Token);
            Task finished = await Task.WhenAny(CompletionTask, delayTask).ConfigureAwait(false);
            if (finished == CompletionTask)
            {
                delayCts.Cancel();
                return true;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        public async Task<(bool Completed, IReadOnlyList<RevitDialogInfo> BlockingDialogs)> WaitForCompletionOrDialogAsync(
            TimeSpan timeout,
            IRevitDialogWatcher? dialogWatcher,
            TimeSpan dialogPersistenceDelay,
            CancellationToken cancellationToken)
        {
            if (CompletionTask.IsCompleted)
            {
                return (true, Array.Empty<RevitDialogInfo>());
            }

            if (timeout <= TimeSpan.Zero)
            {
                return (false, Array.Empty<RevitDialogInfo>());
            }

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Task delayTask = Task.Delay(timeout, waitCts.Token);

            Task<IReadOnlyList<RevitDialogInfo>>? dialogTask = null;
            if (dialogWatcher != null && TargetProcessId is int pid && pid > 0)
            {
                dialogTask = dialogWatcher.WaitForPersistentDialogAsync(
                    pid,
                    TargetMainWindowHandle,
                    dialogPersistenceDelay,
                    waitCts.Token);
            }

            Task finished = dialogTask != null
                ? await Task.WhenAny(CompletionTask, delayTask, dialogTask).ConfigureAwait(false)
                : await Task.WhenAny(CompletionTask, delayTask).ConfigureAwait(false);

            waitCts.Cancel();

            if (finished == CompletionTask || CompletionTask.IsCompleted)
            {
                return (true, Array.Empty<RevitDialogInfo>());
            }

            if (dialogTask != null && finished == dialogTask && dialogTask.Status == TaskStatus.RanToCompletion)
            {
                IReadOnlyList<RevitDialogInfo> dialogs = dialogTask.Result;
                if (dialogs != null && dialogs.Count > 0)
                {
                    return (false, dialogs);
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            return (false, Array.Empty<RevitDialogInfo>());
        }

        public JsonRpcResponse BuildModalBlockedResponseFor(
            object? idValue,
            McpToolContext context,
            IReadOnlyList<RevitDialogInfo> dialogs)
        {
            int pid = TargetProcessId ?? (dialogs.Count > 0 ? dialogs[0].ProcessId : 0);
            string payload = JsonSerializer.Serialize(new
            {
                status = "modal_blocked",
                jobId = JobId,
                toolName = ToolName,
                processId = pid,
                elapsedSeconds = Math.Round(Elapsed.TotalSeconds, 1),
                activeDialogs = dialogs,
                hint = $"Operation '{ToolName}' is paused by a modal dialog in Revit (PID {pid}) and continues running in the background. " +
                       $"Inspect activeDialogs above and call manage_dialogs(action='click', processId={pid}, ...) to dismiss safe dialogs " +
                       $"(ask the user first if any button has isDangerous=true), then call get_job_status(jobId='{JobId}') to retrieve the completed result."
            }, context.JsonOptions);
            return context.FormatMcpTextResult(idValue, payload);
        }

        public JsonRpcResponse BuildResponseFor(object? idValue, McpToolContext context)
        {
            switch (Status)
            {
                case McpJobStatus.Completed when ResultResponse != null:
                    return ResultResponse.Error != null
                        ? JsonRpcResponse.CreateError(idValue, ResultResponse.Error.Code, ResultResponse.Error.Message, ResultResponse.Error.Data)
                        : JsonRpcResponse.Success(idValue, ResultResponse.Result);

                case McpJobStatus.Canceled:
                    string cancelPayload = JsonSerializer.Serialize(new
                    {
                        status = "canceled",
                        jobId = JobId,
                        toolName = ToolName,
                        elapsedSeconds = Math.Round(Elapsed.TotalSeconds, 1),
                        message = $"Background job '{JobId}' ({ToolName}) was canceled."
                    }, context.JsonOptions);
                    return context.FormatMcpTextResult(idValue, cancelPayload, isError: true);

                case McpJobStatus.Failed:
                    return context.FormatMcpErrorResult(idValue, ErrorMessage ?? $"Tool '{ToolName}' failed.");

                default:
                    string runningPayload = JsonSerializer.Serialize(new
                    {
                        status = "running",
                        jobId = JobId,
                        toolName = ToolName,
                        elapsedSeconds = Math.Round(Elapsed.TotalSeconds, 1),
                        hint = $"Operation '{ToolName}' is still running. Call get_job_status with jobId '{JobId}' to wait for completion or cancel_job to abort."
                    }, context.JsonOptions);
                    return context.FormatMcpTextResult(idValue, runningPayload);
            }
        }
    }

    /// <summary>
    /// Hybrid job manager that executes tool calls synchronously up to a threshold (default 25s)
    /// and promotes long-running calls into background jobs pollable via get_job_status / cancel_job.
    /// </summary>
    public sealed class McpJobManager
    {
        public static readonly TimeSpan DefaultSyncThreshold = TimeSpan.FromSeconds(25);
        public static readonly TimeSpan DefaultDialogPersistenceDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan CompletedJobRetention = TimeSpan.FromMinutes(30);
        private const int MaxRetainedCompletedJobs = 100;

        private readonly ConcurrentDictionary<string, McpJobEntry> _jobs = new(StringComparer.Ordinal);
        private readonly TimeSpan _defaultSyncThreshold;
        private readonly IRevitDialogWatcher _dialogWatcher;
        private readonly TimeSpan _dialogPersistenceDelay;

        public McpJobManager(
            TimeSpan? defaultSyncThreshold = null,
            IRevitDialogWatcher? dialogWatcher = null,
            TimeSpan? dialogPersistenceDelay = null)
        {
            _defaultSyncThreshold = defaultSyncThreshold ?? DefaultSyncThreshold;
            _dialogWatcher = dialogWatcher ?? new Win32RevitDialogWatcher();
            _dialogPersistenceDelay = dialogPersistenceDelay ?? DefaultDialogPersistenceDelay;
        }

        public int ActiveAndRetainedCount => _jobs.Count;

        public Task<(bool Completed, IReadOnlyList<RevitDialogInfo> BlockingDialogs)> WaitForJobAsync(
            McpJobEntry entry,
            TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            return entry.WaitForCompletionOrDialogAsync(
                timeout,
                _dialogWatcher,
                _dialogPersistenceDelay,
                cancellationToken);
        }

        public async Task<JsonRpcResponse> RunWithThresholdAsync(
            string toolName,
            object? idValue,
            McpToolContext context,
            Func<CancellationToken, Task<JsonRpcResponse>> work,
            CancellationToken callerCancellationToken,
            TimeSpan? syncThresholdOverride = null,
            int? targetProcessId = null,
            long targetMainWindowHandle = 0)
        {
            TimeSpan syncThreshold = syncThresholdOverride ?? _defaultSyncThreshold;
            string jobId = Guid.NewGuid().ToString("N").Substring(0, 12);
            var jobCts = new CancellationTokenSource();
            var entry = new McpJobEntry(jobId, toolName, jobCts, targetProcessId, targetMainWindowHandle);

            _jobs[jobId] = entry;
            PruneOldCompletedJobs();

            entry.Start(work);

            if (syncThreshold <= TimeSpan.Zero)
            {
                return entry.BuildResponseFor(idValue, context);
            }

            IReadOnlyList<RevitDialogInfo> blockingDialogs = Array.Empty<RevitDialogInfo>();

            // While waiting synchronously before promotion, propagate caller cancellation to the job.
            // Once promoted to background, detach caller cancellation so the job keeps running.
            using (var callerReg = callerCancellationToken.Register(() => entry.Cancel()))
            {
                var (finished, dialogs) = await entry.WaitForCompletionOrDialogAsync(
                    syncThreshold,
                    _dialogWatcher,
                    _dialogPersistenceDelay,
                    callerCancellationToken).ConfigureAwait(false);

                if (finished)
                {
                    if (callerCancellationToken.IsCancellationRequested && entry.Status == McpJobStatus.Canceled)
                    {
                        _jobs.TryRemove(jobId, out _);
                        throw new OperationCanceledException(callerCancellationToken);
                    }

                    _jobs.TryRemove(jobId, out _);
                    return entry.BuildResponseFor(idValue, context);
                }

                blockingDialogs = dialogs;
            }

            if (blockingDialogs.Count > 0)
            {
                return entry.BuildModalBlockedResponseFor(idValue, context, blockingDialogs);
            }

            // Promoted to background job: return running status with jobId.
            string runningPayload = JsonSerializer.Serialize(new
            {
                status = "running",
                jobId = entry.JobId,
                toolName = entry.ToolName,
                elapsedSeconds = Math.Round(entry.Elapsed.TotalSeconds, 1),
                hint = $"Tool '{entry.ToolName}' did not finish within {syncThreshold.TotalSeconds:0.#}s and continues running in the background. On large Revit models, heavy operations can normally take up to ~10 minutes. Call get_job_status with jobId='{entry.JobId}' to wait for completion and retrieve the result (do not cancel unless asked)."
            }, context.JsonOptions);

            return context.FormatMcpTextResult(idValue, runningPayload);
        }

        public bool TryGetJob(string jobId, out McpJobEntry? entry)
        {
            return _jobs.TryGetValue(jobId, out entry);
        }

        public void CancelAll()
        {
            foreach (var entry in _jobs.Values)
            {
                entry.Cancel();
            }
        }

        private void PruneOldCompletedJobs()
        {
            DateTime cutoff = DateTime.UtcNow - CompletedJobRetention;
            foreach (var kvp in _jobs)
            {
                if (kvp.Value.IsCompleted && kvp.Value.CompletedAtUtc < cutoff)
                {
                    _jobs.TryRemove(kvp.Key, out _);
                }
            }

            var completed = _jobs.Values
                .Where(j => j.IsCompleted)
                .OrderByDescending(j => j.CompletedAtUtc)
                .Skip(MaxRetainedCompletedJobs)
                .ToList();

            foreach (var old in completed)
            {
                _jobs.TryRemove(old.JobId, out _);
            }
        }
    }
}
