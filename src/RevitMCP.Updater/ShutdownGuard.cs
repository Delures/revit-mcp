using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace RevitMCP.Updater
{
    /// <summary>
    /// Best-effort shutdown guard. Windows shows "this app is preventing shutdown" and still lets
    /// the user force a shutdown, which is the most a normal desktop app can do.
    /// </summary>
    internal sealed class ShutdownGuard
    {
        private const int WM_QUERYENDSESSION = 0x0011;
        private const int WM_ENDSESSION = 0x0018;

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool ShutdownBlockReasonCreate(IntPtr hWnd, string reason);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool ShutdownBlockReasonDestroy(IntPtr hWnd);

        private Window? _window;
        private HwndSource? _source;
        private IntPtr _handle = IntPtr.Zero;
        private bool _active;
        private string _reason = string.Empty;

        public void Attach(Window window, string reason)
        {
            _window = window;
            _reason = reason;

            window.SourceInitialized += OnSourceInitialized;
            if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            {
                OnSourceInitialized(window, EventArgs.Empty);
            }
        }

        public void SetReason(string reason)
        {
            _reason = reason;
            if (_active && _handle != IntPtr.Zero)
            {
                ShutdownBlockReasonCreate(_handle, _reason);
            }
        }

        public void Activate()
        {
            _active = true;
            if (_handle != IntPtr.Zero)
            {
                ShutdownBlockReasonCreate(_handle, _reason);
            }
        }

        public void Release()
        {
            _active = false;
            if (_handle != IntPtr.Zero)
            {
                ShutdownBlockReasonDestroy(_handle);
            }

            if (_source != null)
            {
                _source.RemoveHook(OnWindowMessage);
                _source = null;
            }

            if (_window != null)
            {
                _window.SourceInitialized -= OnSourceInitialized;
                _window = null;
            }

            _handle = IntPtr.Zero;
        }

        private void OnSourceInitialized(object? sender, EventArgs e)
        {
            if (_window == null)
                return;

            IntPtr handle = new WindowInteropHelper(_window).Handle;
            if (handle == IntPtr.Zero || handle == _handle)
                return;

            _handle = handle;
            _source = HwndSource.FromHwnd(handle);
            _source?.AddHook(OnWindowMessage);

            if (_active)
            {
                ShutdownBlockReasonCreate(_handle, _reason);
            }
        }

        private IntPtr OnWindowMessage(
            IntPtr hwnd,
            int msg,
            IntPtr wParam,
            IntPtr lParam,
            ref bool handled)
        {
            if (msg == WM_QUERYENDSESSION && _active)
            {
                handled = true;
                return new IntPtr(0);
            }

            if (msg == WM_ENDSESSION && wParam != IntPtr.Zero)
            {
                // The session is ending anyway; never block a forced shutdown.
                _active = false;
            }

            return IntPtr.Zero;
        }
    }
}
