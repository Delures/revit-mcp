using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace RevitMCP.Shared.Ipc
{
    /// <summary>
    /// Typed exception thrown when Revit UI cannot accept or start a dispatched task
    /// (for example because a modal dialog is open, Revit is starting/busy, or the
    /// start-acquire timeout elapsed before Revit became idle).
    /// </summary>
    public class RevitUiBusyException : Exception
    {
        public string? UiState { get; }
        public string? BusyReason { get; }

        public RevitUiBusyException(string message, string? uiState = null, string? busyReason = null)
            : base(message)
        {
            UiState = uiState;
            BusyReason = busyReason;
        }
    }

    public enum TaskPumpRaiseResult
    {
        Accepted = 0,
        Pending = 1,
        Denied = 2,
        TimedOut = 3
    }

    public class QueuedTask<TContext>
    {
        private const int StatePending = 0;
        private const int StateStarted = 1;
        private const int StateCanceled = 2;

        private int _state = StatePending;
        private readonly object _waitHandlesLock = new object();
        private Timer? _acquireTimer;
        private CancellationTokenRegistration _ctr;

        public Func<TContext, object?> Action { get; set; } = null!;
        public TaskCompletionSource<object?> CompletionSource { get; set; } = null!;
        public string ActionSummary { get; set; } = string.Empty;
        public string AgentName { get; set; } = string.Empty;
        public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;

        public bool IsPending => Volatile.Read(ref _state) == StatePending;
        public bool IsStarted => Volatile.Read(ref _state) == StateStarted;
        public bool IsCanceled => Volatile.Read(ref _state) == StateCanceled;

        /// <summary>
        /// Atomically transitions the task from Pending to Started.
        /// Returns false if the task was already canceled or started.
        /// </summary>
        public bool TryMarkStarted()
        {
            if (Interlocked.CompareExchange(ref _state, StateStarted, StatePending) != StatePending)
            {
                return false;
            }

            CleanupWaitHandles();
            return true;
        }

        /// <summary>
        /// Atomically transitions the task from Pending to Canceled.
        /// Returns false if the task already started or was already canceled.
        /// </summary>
        public bool TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, StateCanceled, StatePending) != StatePending)
            {
                return false;
            }

            CleanupWaitHandles();
            return true;
        }

        internal void AttachWaitHandles(Timer? timer, CancellationTokenRegistration ctr)
        {
            lock (_waitHandlesLock)
            {
                if (Volatile.Read(ref _state) != StatePending)
                {
                    timer?.Dispose();
                    ctr.Dispose();
                    return;
                }

                _acquireTimer = timer;
                _ctr = ctr;
            }
        }

        internal void CleanupWaitHandles()
        {
            Timer? timer;
            CancellationTokenRegistration ctr;
            lock (_waitHandlesLock)
            {
                timer = _acquireTimer;
                _acquireTimer = null;
                ctr = _ctr;
                _ctr = default;
            }

            timer?.Dispose();
            ctr.Dispose();
        }
    }

    /// <summary>
    /// Thread-safe, Revit-API-agnostic task queue with two-phase dispatch:
    /// a bounded start-acquire phase (so tasks do not hang indefinitely when the UI thread
    /// never pumps) and a non-preemptive execution phase once started.
    /// </summary>
    public class QueuedTaskDispatcher<TContext>
    {
        public static readonly TimeSpan DefaultStartAcquireTimeout = TimeSpan.FromSeconds(5);

        private readonly ConcurrentQueue<QueuedTask<TContext>> _queue = new ConcurrentQueue<QueuedTask<TContext>>();
        private readonly ConcurrentQueue<QueuedTask<TContext>> _readOnlyQueue = new ConcurrentQueue<QueuedTask<TContext>>();
        private readonly Func<TaskPumpRaiseResult> _raisePump;
        private readonly TimeSpan _defaultAcquireTimeout;

        private Action<QueuedTask<TContext>>? _onTaskExecuting;
        private Action<QueuedTask<TContext>, bool, string?>? _onTaskCompleted;
        private int _executingDepth;
        private volatile string? _currentActionSummary;

        public Func<bool>? IsEditModeActive { get; set; }

        public bool IsExecuting => Volatile.Read(ref _executingDepth) > 0;
        public string? CurrentActionSummary => _currentActionSummary;

        public QueuedTaskDispatcher(
            Func<TaskPumpRaiseResult> raisePump,
            TimeSpan? defaultAcquireTimeout = null)
        {
            _raisePump = raisePump ?? throw new ArgumentNullException(nameof(raisePump));
            _defaultAcquireTimeout = defaultAcquireTimeout ?? DefaultStartAcquireTimeout;
        }

        public void RegisterCallbacks(
            Action<QueuedTask<TContext>> onTaskExecuting,
            Action<QueuedTask<TContext>, bool, string?> onTaskCompleted)
        {
            _onTaskExecuting = onTaskExecuting;
            _onTaskCompleted = onTaskCompleted;
        }

        public Task<object?> DispatchAsync(
            Func<TContext, object?> action,
            string actionSummary = "",
            string agentName = "Agent",
            CancellationToken cancellationToken = default,
            bool readOnly = false,
            TimeSpan? acquireTimeout = null)
        {
            if (action == null) throw new ArgumentNullException(nameof(action));

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return tcs.Task;
            }

            var task = new QueuedTask<TContext>
            {
                Action = action,
                CompletionSource = tcs,
                ActionSummary = actionSummary ?? string.Empty,
                AgentName = agentName ?? string.Empty,
                QueuedAtUtc = DateTime.UtcNow
            };

            bool useIdlingPump = readOnly && (IsEditModeActive?.Invoke() ?? false);
            if (useIdlingPump)
            {
                _readOnlyQueue.Enqueue(task);
            }
            else
            {
                _queue.Enqueue(task);
                TaskPumpRaiseResult raiseResult = _raisePump();
                if (raiseResult == TaskPumpRaiseResult.Denied || raiseResult == TaskPumpRaiseResult.TimedOut)
                {
                    if (task.TryCancel())
                    {
                        string reason = raiseResult == TaskPumpRaiseResult.Denied
                            ? "ExternalEventRequest.Denied"
                            : "ExternalEventRequest.TimedOut";
                        tcs.TrySetException(new RevitUiBusyException(
                            $"Revit rejected the execution request ({reason}). Revit UI may be busy, shutting down, or blocked by a modal dialog."));
                    }

                    return tcs.Task;
                }
            }

            // If a synchronous test pump already executed the task, skip creating wait handles.
            if (!task.IsPending)
            {
                return tcs.Task;
            }

            TimeSpan effectiveTimeout = acquireTimeout ?? _defaultAcquireTimeout;
            Timer? timer = null;
            if (effectiveTimeout != Timeout.InfiniteTimeSpan)
            {
                TimeSpan dueTime = effectiveTimeout > TimeSpan.Zero
                    ? effectiveTimeout
                    : TimeSpan.FromMilliseconds(1);

                timer = new Timer(_ =>
                {
                    if (task.TryCancel())
                    {
                        string op = string.IsNullOrWhiteSpace(task.ActionSummary)
                            ? "operation"
                            : $"'{task.ActionSummary}'";
                        tcs.TrySetException(new RevitUiBusyException(
                            $"Revit UI did not become idle within {dueTime.TotalSeconds:0.##}s to start {op}. " +
                            "Revit may be busy with a modal dialog, opening/saving a model, or still starting up."));
                    }
                }, null, dueTime, Timeout.InfiniteTimeSpan);
            }

            CancellationTokenRegistration ctr = default;
            if (cancellationToken.CanBeCanceled)
            {
                ctr = cancellationToken.Register(() =>
                {
                    if (task.TryCancel())
                    {
                        tcs.TrySetCanceled(cancellationToken);
                    }
                });
            }

            task.AttachWaitHandles(timer, ctr);
            return tcs.Task;
        }

        public void Execute(TContext context)
        {
            Drain(_queue, context);
            Drain(_readOnlyQueue, context);
        }

        public void ExecuteReadOnly(TContext context)
        {
            Drain(_readOnlyQueue, context);
        }

        private void Drain(ConcurrentQueue<QueuedTask<TContext>> queue, TContext context)
        {
            while (queue.TryDequeue(out var task))
            {
                if (!task.TryMarkStarted())
                {
                    continue;
                }

                string? previousSummary = _currentActionSummary;
                _currentActionSummary = task.ActionSummary;
                Interlocked.Increment(ref _executingDepth);
                try
                {
                    _onTaskExecuting?.Invoke(task);
                    object? result = task.Action(context);
                    task.CompletionSource.TrySetResult(result);
                    _onTaskCompleted?.Invoke(task, true, null);
                }
                catch (Exception ex)
                {
                    task.CompletionSource.TrySetException(ex);
                    _onTaskCompleted?.Invoke(task, false, ex.Message);
                }
                finally
                {
                    _currentActionSummary = previousSummary;
                    Interlocked.Decrement(ref _executingDepth);
                }
            }
        }
    }
}
