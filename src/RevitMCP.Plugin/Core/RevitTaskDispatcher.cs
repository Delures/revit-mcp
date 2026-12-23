using System;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using RevitMCP.Shared.Ipc;

namespace RevitMCP.Plugin.Core
{
    public class RevitTask : QueuedTask<UIApplication>
    {
    }

    public class RevitTaskDispatcher : IExternalEventHandler
    {
        private readonly ExternalEvent? _externalEvent;
        private readonly QueuedTaskDispatcher<UIApplication> _inner;

        /// <summary>
        /// Set by the application. Read-only work is serviced from Idling instead of
        /// ExternalEvent while this returns true, because Revit does not fire ExternalEvent
        /// during sketch / in-place / group edit modes.
        /// </summary>
        public Func<bool>? IsEditModeActive
        {
            get => _inner.IsEditModeActive;
            set => _inner.IsEditModeActive = value;
        }

        /// <summary>
        /// Read-only work queued for Idling needs one more Idling tick, and an idle Revit raises none until a
        /// message arrives; this posts one.
        /// </summary>
        public Action? WakeIdling { get; set; }

        public bool IsExecuting => _inner.IsExecuting;
        public string? CurrentActionSummary => _inner.CurrentActionSummary;

        public RevitTaskDispatcher()
            : this(null, null)
        {
            _externalEvent = ExternalEvent.Create(this);
        }

        internal RevitTaskDispatcher(
            Func<TaskPumpRaiseResult>? raisePump,
            TimeSpan? defaultAcquireTimeout)
        {
            _inner = new QueuedTaskDispatcher<UIApplication>(
                raisePump ?? RaiseExternalEvent,
                defaultAcquireTimeout);
        }

        private TaskPumpRaiseResult RaiseExternalEvent()
        {
            if (_externalEvent == null)
            {
                return TaskPumpRaiseResult.Denied;
            }

            ExternalEventRequest req = _externalEvent.Raise();
            return req switch
            {
                ExternalEventRequest.Accepted => TaskPumpRaiseResult.Accepted,
                ExternalEventRequest.Pending => TaskPumpRaiseResult.Pending,
                ExternalEventRequest.TimedOut => TaskPumpRaiseResult.TimedOut,
                _ => TaskPumpRaiseResult.Denied
            };
        }

        public void RegisterCallbacks(
            Action<QueuedTask<UIApplication>> onTaskExecuting,
            Action<QueuedTask<UIApplication>, bool, string?> onTaskCompleted)
        {
            _inner.RegisterCallbacks(onTaskExecuting, onTaskCompleted);
        }

        public Task<object?> DispatchAsync(
            Func<UIApplication, object?> action,
            string actionSummary = "",
            string agentName = "Agent",
            CancellationToken cancellationToken = default,
            bool readOnly = false,
            TimeSpan? acquireTimeout = null)
        {
            bool viaIdling = readOnly && (IsEditModeActive?.Invoke() ?? false);
            Task<object?> task = _inner.DispatchAsync(
                action,
                actionSummary,
                agentName,
                cancellationToken,
                readOnly,
                acquireTimeout);
            if (viaIdling)
            {
                WakeIdling?.Invoke();
            }

            return task;
        }

        public void Execute(UIApplication app)
        {
            _inner.Execute(app);
        }

        /// <summary>
        /// Runs read-only tasks from the Idling event, including during edit modes where
        /// ExternalEvent is not delivered. Must be called on the Revit UI thread.
        /// </summary>
        public void ExecuteReadOnly(UIApplication app)
        {
            _inner.ExecuteReadOnly(app);
        }

        public string GetName()
        {
            return "RevitMcpTaskDispatcher";
        }
    }
}
