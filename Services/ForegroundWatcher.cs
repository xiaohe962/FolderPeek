using System;
using System.Windows;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public class ForegroundWatcher : IDisposable
    {
        private IntPtr _hHook = IntPtr.Zero;
        private readonly Win32.WinEventDelegate _delegate;
        private readonly object _hookLock = new();
        private bool _isDisposed = false;

        public event Action? ForegroundChanged;

        public ForegroundWatcher()
        {
            _delegate = WinEventProc;
            InstallHook();
        }

        private void InstallHook()
        {
            if (_hHook != IntPtr.Zero) return;
            _hHook = Win32.SetWinEventHook(
                Win32.EVENT_SYSTEM_FOREGROUND,
                Win32.EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _delegate,
                0,
                0,
                Win32.WINEVENT_OUTOFCONTEXT);
        }

        public void ReinstallHooks()
        {
            var app = Application.Current;
            if (app != null && !app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.Invoke(ReinstallHooks);
                return;
            }

            lock (_hookLock)
            {
                if (_isDisposed) return;

                if (_hHook != IntPtr.Zero)
                {
                    Win32.UnhookWinEvent(_hHook);
                    _hHook = IntPtr.Zero;
                }

                InstallHook();
            }
        }

        private void WinEventProc(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
        {
            ForegroundChanged?.Invoke();
        }

        public void Dispose()
        {
            lock (_hookLock)
            {
                _isDisposed = true;
                if (_hHook != IntPtr.Zero)
                {
                    Win32.UnhookWinEvent(_hHook);
                    _hHook = IntPtr.Zero;
                }
            }
        }
    }
}
