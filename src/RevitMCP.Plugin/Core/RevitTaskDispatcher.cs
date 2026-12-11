using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;

namespace RevitMCP.Plugin.Core
{
    public class RevitTask
    {
        public Func<UIApplication, object?> Action { get; set; } = null!;
        public TaskCompletionSource<object?> CompletionSource { get; set; } = null!;
        public string ActionSummary { get; set; } = string.Empty;
        public string AgentName { get; set; } = string.Empty;
        public DateTime QueuedAtUtc { get; set; } = DateTime.UtcNow;
    }

    public class RevitTaskDispatcher : IExternalEventHandler
    {
        private readonly ExternalEvent _externalEvent;
        private readonly ConcurrentQueue<RevitTask> _queue = new ConcurrentQueue<RevitTask>();
        private readonly ConcurrentQueue<RevitTask> _readOnlyQueue = new ConcurrentQueue<RevitTask>();
        private Action<RevitTask>? _onTaskExecuting;
        private Action<RevitTask, bool, string?>? _onTaskCompleted;

        /// <summary>
        /// Set by the application. Read-only work is serviced from Idling instead of
        /// ExternalEvent while this returns true, because Revit does not fire ExternalEvent
        /// during sketch / in-place / group edit modes.
        /// </summary>
        public Func<bool>? IsEditModeActive { get; set; }

        public RevitTaskDispatcher()
        {
            _externalEvent = ExternalEvent.Create(this);
        }

        public void RegisterCallbacks(
            Action<RevitTask> onTaskExecuting,
            Action<RevitTask, bool, string?> onTaskCompleted)
        {
            _onTaskExecuting = onTaskExecuting;
            _onTaskCompleted = onTaskCompleted;
        }

        public Task<object?> DispatchAsync(
            Func<UIApplication, object?> action,
            string actionSummary = "",
            string agentName = "Agent",
            CancellationToken cancellationToken = default,
            bool readOnly = false)
        {
            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (cancellationToken.IsCancellationRequested)
            {
                tcs.TrySetCanceled(cancellationToken);
                return tcs.Task;
            }

            var task = new RevitTask
            {
                Action = action,
                CompletionSource = tcs,
                ActionSummary = actionSummary,
                AgentName = agentName,
                QueuedAtUtc = DateTime.UtcNow
            };

            // Read-only work can be serviced by Idling while an edit mode is active. In the
            // normal idle state it stays on the ordered ExternalEvent queue so that a query
            // issued after a modification observes that modification.
            bool useIdlingPump = readOnly && (IsEditModeActive?.Invoke() ?? false);
            if (useIdlingPump)
            {
                _readOnlyQueue.Enqueue(task);
            }
            else
            {
                _queue.Enqueue(task);
                _externalEvent.Raise();
            }

            return tcs.Task;
        }

        public void Execute(UIApplication app)
        {
            Drain(_queue, app);
            Drain(_readOnlyQueue, app);
        }

        /// <summary>
        /// Runs read-only tasks from the Idling event, including during edit modes where
        /// ExternalEvent is not delivered. Must be called on the Revit UI thread.
        /// </summary>
        public void ExecuteReadOnly(UIApplication app)
        {
            Drain(_readOnlyQueue, app);
        }

        private void Drain(ConcurrentQueue<RevitTask> queue, UIApplication app)
        {
            while (queue.TryDequeue(out var task))
            {
                _onTaskExecuting?.Invoke(task);
                try
                {
                    object? result = task.Action(app);
                    task.CompletionSource.TrySetResult(result);
                    _onTaskCompleted?.Invoke(task, true, null);
                }
                catch (Exception ex)
                {
                    task.CompletionSource.TrySetException(ex);
                    _onTaskCompleted?.Invoke(task, false, ex.Message);
                }
            }
        }

        public string GetName()
        {
            return "RevitMcpTaskDispatcher";
        }
    }
}
