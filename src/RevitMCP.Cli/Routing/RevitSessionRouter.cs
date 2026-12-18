using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Shared.Session;

namespace RevitMCP.Cli.Routing
{
    public class RevitSessionRouter
    {
        private int? _selectedPid;
        private readonly AsyncLocal<int?> _callPid = new AsyncLocal<int?>();
        private readonly SemaphoreSlim _clientLock = new(1, 1);
        private readonly Dictionary<string, RevitMcpClient> _clientsByPipe = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Targets one Revit process for the current async call, without changing the sticky
        /// select_revit_instance choice. Nested scopes restore the previous target.
        /// </summary>
        public IDisposable UseInstance(int pid)
        {
            if (pid <= 0) throw new ArgumentOutOfRangeException(nameof(pid), "Process ID must be positive.");
            return new CallInstanceScope(this, pid);
        }

        private sealed class CallInstanceScope : IDisposable
        {
            private readonly RevitSessionRouter _router;
            private readonly int? _previousPid;
            private bool _disposed;

            public CallInstanceScope(RevitSessionRouter router, int pid)
            {
                _router = router;
                _previousPid = router._callPid.Value;
                router._callPid.Value = pid;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _router._callPid.Value = _previousPid;
            }
        }

        public void SelectInstance(int pid)
        {
            var sessions = SessionRegistry.GetActiveSessions();
            var target = sessions.FirstOrDefault(s => s.ProcessId == pid);
            if (target == null)
            {
                throw new ArgumentException($"Revit session with PID {pid} was not found among active sessions.");
            }

            _selectedPid = pid;
        }

        public List<RevitSessionInfo> GetActiveSessions()
        {
            return SessionRegistry.GetActiveSessions();
        }

        /// <summary>
        /// Session the router would talk to right now, or null when the target is ambiguous.
        /// Used to filter knowledge by Revit version without connecting.
        /// </summary>
        public RevitSessionInfo? TryGetTargetSession()
        {
            var sessions = SessionRegistry.GetActiveSessions();

            int? callPid = _callPid.Value;
            if (callPid.HasValue)
            {
                return sessions.FirstOrDefault(s => s.ProcessId == callPid.Value);
            }

            if (_selectedPid.HasValue)
            {
                return sessions.FirstOrDefault(s => s.ProcessId == _selectedPid.Value);
            }

            return sessions.Count == 1 ? sessions[0] : null;
        }

        public async Task<RevitMcpClient> GetClientAsync(CancellationToken cancellationToken = default)
        {
            var sessions = SessionRegistry.GetActiveSessions();

            if (sessions.Count == 0)
            {
                throw new InvalidOperationException(
                    "No active Revit instances found with the Revit MCP plugin loaded. Please start Revit and open a project.");
            }

            RevitSessionInfo target;
            int? callPid = _callPid.Value;

            if (callPid.HasValue)
            {
                target = sessions.FirstOrDefault(s => s.ProcessId == callPid.Value)
                    ?? throw new InvalidOperationException(
                        $"Revit instance with PID {callPid.Value} was not found among active sessions. Call 'list_revit_instances' to see live PIDs.");
            }
            else if (_selectedPid.HasValue)
            {
                target = sessions.FirstOrDefault(s => s.ProcessId == _selectedPid.Value)
                    ?? throw new InvalidOperationException($"Previously selected Revit instance (PID {_selectedPid.Value}) is no longer running.");
            }
            else if (sessions.Count == 1)
            {
                target = sessions[0];
            }
            else
            {
                string instancesSummary = string.Join(", ", sessions.Select(s => $"PID: {s.ProcessId} (Revit {s.RevitVersion}, Doc: {s.ActiveDocumentTitle ?? "None"})"));
                throw new InvalidOperationException(
                    $"Multiple Revit instances are active ({instancesSummary}). Use tool 'select_revit_instance' with 'processId' to target one.");
            }

            await _clientLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // Prune clients for pipes that are no longer among active sessions.
                var livePipes = new HashSet<string>(sessions.Select(s => s.PipeName), StringComparer.OrdinalIgnoreCase);
                foreach (string deadPipe in _clientsByPipe.Keys.Where(p => !livePipes.Contains(p)).ToList())
                {
                    if (_clientsByPipe.Remove(deadPipe, out var deadClient))
                    {
                        try { deadClient.Dispose(); } catch { }
                    }
                }

                if (_clientsByPipe.TryGetValue(target.PipeName, out var existingClient))
                {
                    if (!existingClient.IsConnected)
                    {
                        await existingClient.ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
                    }
                    return existingClient;
                }

                var client = new RevitMcpClient(target.PipeName);
                try
                {
                    await client.ConnectAsync(3000, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }

                _clientsByPipe[target.PipeName] = client;
                return client;
            }
            finally
            {
                _clientLock.Release();
            }
        }
    }
}
