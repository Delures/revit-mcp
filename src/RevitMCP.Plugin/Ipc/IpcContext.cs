using System;
using RevitMCP.Plugin.Core;
using RevitMCP.Shared.Session;

namespace RevitMCP.Plugin.Ipc
{
    /// <summary>
    /// Shared dependencies and contextual services for IPC request execution.
    /// </summary>
    public class IpcContext
    {
        public RevitTaskDispatcher Dispatcher { get; }
        public ActivityEventPublisher? ActivityPublisher { get; }
        public Func<RevitSessionInfo> SessionInfoProvider { get; }

        public IpcContext(
            RevitTaskDispatcher dispatcher,
            ActivityEventPublisher? activityPublisher,
            Func<RevitSessionInfo> sessionInfoProvider)
        {
            Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            ActivityPublisher = activityPublisher;
            SessionInfoProvider = sessionInfoProvider ?? throw new ArgumentNullException(nameof(sessionInfoProvider));
        }
    }
}
