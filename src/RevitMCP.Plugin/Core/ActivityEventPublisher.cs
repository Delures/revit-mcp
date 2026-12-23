using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using RevitMCP.Shared.Activity;
using RevitMCP.Shared.AppControl;
using RevitMCP.Shared.Session;

namespace RevitMCP.Plugin.Core
{
    /// <summary>
    /// Publishes agent activity events from the headless Revit plugin to the shared JSONL feed
    /// and pushes live updates to RevitMCP.App via AppControlPipe (fire-and-forget, never blocks Revit).
    /// </summary>
    public sealed class ActivityEventPublisher
    {
        private readonly ActivityFeedStore _store;
        private readonly Func<RevitSessionInfo> _sessionProvider;
        private readonly ConcurrentDictionary<string, ActivityEvent> _inFlight = new ConcurrentDictionary<string, ActivityEvent>();

        public ActivityEventPublisher(Func<RevitSessionInfo> sessionProvider, ActivityFeedStore? store = null)
        {
            _sessionProvider = sessionProvider ?? throw new ArgumentNullException(nameof(sessionProvider));
            _store = store ?? new ActivityFeedStore();
        }

        public string BeginActivity(string agentName, string summary, string? toolName = null)
        {
            RevitSessionInfo? session = TryGetSession();
            var ev = new ActivityEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                ProcessId = session?.ProcessId,
                RevitVersion = session?.RevitVersion,
                DocumentKey = session?.ActiveDocumentKey,
                DocumentTitle = session?.ActiveDocumentTitle,
                AgentName = string.IsNullOrWhiteSpace(agentName) ? "Agent" : agentName,
                ToolName = toolName,
                Summary = summary ?? string.Empty,
                Status = ActivityStatuses.Running
            };

            _inFlight[ev.Id] = ev;
            PushLive(ev);
            return ev.Id;
        }

        public void CompleteActivity(
            string id,
            string status,
            long durationMs,
            List<long>? affectedElementIds = null,
            string? errorMessage = null)
        {
            if (string.IsNullOrEmpty(id)) return;

            if (!_inFlight.TryRemove(id, out ActivityEvent? ev) || ev == null)
            {
                RevitSessionInfo? session = TryGetSession();
                ev = new ActivityEvent
                {
                    Id = id,
                    TimestampUtc = DateTime.UtcNow,
                    ProcessId = session?.ProcessId,
                    RevitVersion = session?.RevitVersion,
                    DocumentTitle = session?.ActiveDocumentTitle
                };
            }

            ev.Status = string.IsNullOrWhiteSpace(status) ? ActivityStatuses.Success : status;
            ev.DurationMs = durationMs;
            ev.AffectedElementIds = affectedElementIds != null && affectedElementIds.Count > 0 ? affectedElementIds : null;
            ev.ErrorMessage = string.IsNullOrWhiteSpace(errorMessage) ? null : errorMessage;

            _store.Append(ev);
            PushLive(ev);
        }

        public void AddActivity(
            string agentName,
            string summary,
            string status,
            long durationMs,
            List<long>? affectedElementIds = null,
            string? errorMessage = null,
            string? toolName = null)
        {
            RevitSessionInfo? session = TryGetSession();
            var ev = new ActivityEvent
            {
                Id = Guid.NewGuid().ToString("N"),
                TimestampUtc = DateTime.UtcNow,
                ProcessId = session?.ProcessId,
                RevitVersion = session?.RevitVersion,
                DocumentKey = session?.ActiveDocumentKey,
                DocumentTitle = session?.ActiveDocumentTitle,
                AgentName = string.IsNullOrWhiteSpace(agentName) ? "Agent" : agentName,
                ToolName = toolName,
                Summary = summary ?? string.Empty,
                Status = string.IsNullOrWhiteSpace(status) ? ActivityStatuses.Success : status,
                DurationMs = durationMs,
                AffectedElementIds = affectedElementIds != null && affectedElementIds.Count > 0 ? affectedElementIds : null,
                ErrorMessage = string.IsNullOrWhiteSpace(errorMessage) ? null : errorMessage
            };

            _store.Append(ev);
            PushLive(ev);
        }

        private RevitSessionInfo? TryGetSession()
        {
            try { return _sessionProvider(); }
            catch { return null; }
        }

        private static void PushLive(ActivityEvent ev)
        {
            AppControlPipe.TrySendFireAndForget(new AppControlMessage
            {
                Command = AppControlCommands.Activity,
                ProcessId = ev.ProcessId,
                Activity = ev
            });
        }
    }
}
