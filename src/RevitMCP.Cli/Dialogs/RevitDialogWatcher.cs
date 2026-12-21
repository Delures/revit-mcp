using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace RevitMCP.Cli.Dialogs
{
    public interface IRevitDialogWatcher
    {
        /// <summary>
        /// Subscribes to dialog appearance events for a Revit process and returns as soon as
        /// at least one modal/actionable dialog remains visible for <paramref name="persistenceDelay"/>.
        /// Returns an empty list if canceled before any persistent dialog appears.
        /// </summary>
        Task<IReadOnlyList<RevitDialogInfo>> WaitForPersistentDialogAsync(
            int processId,
            long mainWindowHandle,
            TimeSpan persistenceDelay,
            CancellationToken cancellationToken);
    }

    /// <summary>
    /// Event-driven Windows modal dialog watcher using SetWinEventHook
    /// (EVENT_SYSTEM_DIALOGSTART + EVENT_OBJECT_SHOW, WINEVENT_OUTOFCONTEXT) scoped to a single Revit PID.
    /// Falls back cleanly to periodic inspection when WinEvent hooks are unavailable.
    /// </summary>
    public sealed class Win32RevitDialogWatcher : IRevitDialogWatcher
    {
        private const uint EVENT_SYSTEM_DIALOGSTART = 0x0010;
        private const uint EVENT_OBJECT_SHOW = 0x8002;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WM_QUIT = 0x0012;
        private const int OBJID_WINDOW = 0;

        private readonly IRevitDialogInspector _inspector;

        public Win32RevitDialogWatcher(IRevitDialogInspector? inspector = null)
        {
            _inspector = inspector ?? new Win32RevitDialogInspector();
        }

        public async Task<IReadOnlyList<RevitDialogInfo>> WaitForPersistentDialogAsync(
            int processId,
            long mainWindowHandle,
            TimeSpan persistenceDelay,
            CancellationToken cancellationToken)
        {
            if (processId <= 0 || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                return Array.Empty<RevitDialogInfo>();
            }

            if (persistenceDelay < TimeSpan.Zero)
            {
                persistenceDelay = TimeSpan.Zero;
            }

            // Signal raised whenever SetWinEventHook observes a dialog/window show in the target Revit process.
            var signal = new SemaphoreSlim(0, 1);
            using var hookScope = StartWinEventHook(processId, signal);

            // Track when each dialog HWND was first seen so transient splash/flash windows are ignored.
            var firstSeenUtc = new Dictionary<long, DateTime>();

            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    IReadOnlyList<RevitDialogInfo> dialogs = _inspector.ListDialogs(processId, mainWindowHandle);
                    var actionable = dialogs
                        .Where(d => d.IsModal || d.Buttons.Count > 0)
                        .ToList();

                    DateTime now = DateTime.UtcNow;

                    if (actionable.Count > 0)
                    {
                        var currentHandles = new HashSet<long>(actionable.Select(d => d.WindowHandle));
                        foreach (long stale in firstSeenUtc.Keys.Where(h => !currentHandles.Contains(h)).ToList())
                        {
                            firstSeenUtc.Remove(stale);
                        }

                        bool anyPersistent = false;
                        foreach (RevitDialogInfo dlg in actionable)
                        {
                            if (!firstSeenUtc.TryGetValue(dlg.WindowHandle, out DateTime seenAt))
                            {
                                firstSeenUtc[dlg.WindowHandle] = now;
                                seenAt = now;
                            }

                            if (now - seenAt >= persistenceDelay)
                            {
                                anyPersistent = true;
                            }
                        }

                        if (anyPersistent)
                        {
                            return actionable;
                        }

                        // A dialog is already visible; re-check right after persistenceDelay elapses.
                        TimeSpan remaining = persistenceDelay - actionable.Max(d => now - firstSeenUtc[d.WindowHandle]);
                        if (remaining < TimeSpan.FromMilliseconds(150))
                        {
                            remaining = TimeSpan.FromMilliseconds(150);
                        }

                        await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    firstSeenUtc.Clear();

                    // Sleep until SetWinEventHook fires (instant wakeup) or fallback poll interval (1.5s) elapses.
                    bool signaled = await signal.WaitAsync(TimeSpan.FromMilliseconds(1500), cancellationToken).ConfigureAwait(false);
                    if (signaled)
                    {
                        // Give DirectUIHWND / WPF a short moment to populate buttons and instruction text.
                        await Task.Delay(150, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal exit when the watched Revit operation completes or caller cancels.
            }
            finally
            {
                signal.Dispose();
            }

            return Array.Empty<RevitDialogInfo>();
        }

        private static IDisposable StartWinEventHook(int processId, SemaphoreSlim signal)
        {
            var scope = new WinEventHookScope(processId, signal);
            scope.Start();
            return scope;
        }

        private sealed class WinEventHookScope : IDisposable
        {
            private readonly int _processId;
            private readonly SemaphoreSlim _signal;
            private Thread? _thread;
            private uint _threadId;
            private readonly ManualResetEventSlim _ready = new(false);
            private volatile bool _disposed;

            // Keep delegate alive while hooks are registered so GC cannot collect the native thunk.
            private WinEventDelegate? _callback;

            public WinEventHookScope(int processId, SemaphoreSlim signal)
            {
                _processId = processId;
                _signal = signal;
            }

            public void Start()
            {
                _thread = new Thread(PumpLoop)
                {
                    IsBackground = true,
                    Name = $"RevitDialogHook-{_processId}"
                };
                _thread.Start();
                _ready.Wait(TimeSpan.FromMilliseconds(500));
            }

            private void PumpLoop()
            {
                _threadId = GetCurrentThreadId();
                IntPtr hookDialog = IntPtr.Zero;
                IntPtr hookShow = IntPtr.Zero;

                try
                {
                    // Force creation of the thread message queue before signaling ready.
                    PeekMessage(out _, IntPtr.Zero, 0, 0, 0);

                    _callback = OnWinEvent;
                    uint pid = unchecked((uint)_processId);

                    hookDialog = SetWinEventHook(
                        EVENT_SYSTEM_DIALOGSTART,
                        EVENT_SYSTEM_DIALOGSTART,
                        IntPtr.Zero,
                        _callback,
                        pid,
                        0,
                        WINEVENT_OUTOFCONTEXT);

                    hookShow = SetWinEventHook(
                        EVENT_OBJECT_SHOW,
                        EVENT_OBJECT_SHOW,
                        IntPtr.Zero,
                        _callback,
                        pid,
                        0,
                        WINEVENT_OUTOFCONTEXT);

                    _ready.Set();

                    while (!_disposed && GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
                    {
                        TranslateMessage(ref msg);
                        DispatchMessage(ref msg);
                    }
                }
                catch
                {
                    _ready.Set();
                }
                finally
                {
                    if (hookDialog != IntPtr.Zero)
                    {
                        try { UnhookWinEvent(hookDialog); } catch { }
                    }
                    if (hookShow != IntPtr.Zero)
                    {
                        try { UnhookWinEvent(hookShow); } catch { }
                    }
                    _callback = null;
                }
            }

            private void OnWinEvent(
                IntPtr hWinEventHook,
                uint eventType,
                IntPtr hwnd,
                int idObject,
                int idChild,
                uint dwEventThread,
                uint dwmsEventTime)
            {
                if (_disposed || hwnd == IntPtr.Zero)
                {
                    return;
                }

                // For EVENT_OBJECT_SHOW only react to top-level window objects to avoid noise from child controls.
                if (eventType == EVENT_OBJECT_SHOW && idObject != OBJID_WINDOW)
                {
                    return;
                }

                try
                {
                    if (_signal.CurrentCount == 0)
                    {
                        _signal.Release();
                    }
                }
                catch
                {
                    // Signal may already be disposed during shutdown.
                }
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;

                uint tid = _threadId;
                if (tid != 0)
                {
                    try { PostThreadMessage(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
                }

                try
                {
                    _thread?.Join(TimeSpan.FromMilliseconds(300));
                }
                catch { }

                _ready.Dispose();
            }
        }

        private delegate void WinEventDelegate(
            IntPtr hWinEventHook,
            uint eventType,
            IntPtr hwnd,
            int idObject,
            int idChild,
            uint dwEventThread,
            uint dwmsEventTime);

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int X;
            public int Y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public POINT pt;
            public uint lPrivate;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(
            uint eventMin,
            uint eventMax,
            IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc,
            uint idProcess,
            uint idThread,
            uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        private static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        private static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern IntPtr DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();
    }
}
