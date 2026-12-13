using System;
using System.Threading;
using System.Windows;
using FolderPeek.Services;
using FolderPeek.UI;
using Microsoft.Win32;

namespace FolderPeek
{
    public partial class App : Application
    {
        private Mutex? _singleInstanceMutex;
        private MouseHookService? _mouseHook;
        private ForegroundWatcher? _foregroundWatcher;
        private TrayManager? _trayManager;
        private PeekWindow? _peekWindow;

        protected override void OnStartup(StartupEventArgs e)
        {
            const string mutexName = "FolderPeek_SingleInstance_Application_Mutex";
            _singleInstanceMutex = new Mutex(true, mutexName, out bool isCreatedNew);

            if (!isCreatedNew)
            {
                Shutdown();
                return;
            }

            base.OnStartup(e);

            _peekWindow = new PeekWindow();
            // 预创建 HWND 与 DWM 亚克力层，杜绝首次弹出时的冷启动白闪与窗口创建延迟
            new System.Windows.Interop.WindowInteropHelper(_peekWindow).EnsureHandle();
            _trayManager = new TrayManager();
            _mouseHook = new MouseHookService();
            _foregroundWatcher = new ForegroundWatcher();

            // 1. 悬停命中时启动定位与呈现
            _mouseHook.ShowRequested += target =>
            {
                _peekWindow.ShowForTarget(target);
            };

            // 2. 窗体排版完毕后，将真实物理外框准确传递给鼠标钩子构建安全凸包
            _peekWindow.WindowPositioned += (target, physicalRect) =>
            {
                _mouseHook.SetWindowVisibleState(true, target.PhysicalBoundingRect, physicalRect, target.FolderPath);
            };

            _mouseHook.HideRequested += () =>
            {
                _peekWindow.FadeOutAndClose();
            };

            // 3. 切屏时立即作废在途悬停请求并强制双轨关闭复位状态
            _foregroundWatcher.ForegroundChanged += () =>
            {
                _mouseHook.InvalidatePendingHover();
                _peekWindow.FadeOutAndClose();
            };

            _trayManager.EnabledToggled += enabled =>
            {
                _mouseHook.IsEnabled = enabled;
            };

            _trayManager.ReloadHooksRequested += ReinstallAllHooks;

            _peekWindow.WindowClosed += () =>
            {
                _mouseHook.SetWindowVisibleState(false, Rect.Empty, Rect.Empty, null);
            };

            // 4. 订阅系统锁屏解锁、休眠唤醒及显示器拓扑/DPI 热插拔事件
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }

        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            ShellItemResolver.InvalidateDesktopPathCache();

            if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _peekWindow?.RefreshDwmBackdrop();
                    ReinstallAllHooks();
                });
            }
            else if (e.Reason == SessionSwitchReason.ConsoleConnect || e.Reason == SessionSwitchReason.RemoteConnect)
            {
                Dispatcher.BeginInvoke(() => _peekWindow?.RefreshDwmBackdrop());
            }
        }

        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                Dispatcher.BeginInvoke(ReinstallAllHooks);
            }
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(() =>
            {
                _mouseHook?.InvalidatePendingHover();
                _peekWindow?.OnDisplaySettingsChanged();
            });
        }

        private void ReinstallAllHooks()
        {
            _peekWindow?.FadeOutAndClose();
            _mouseHook?.ReinstallHooks();
            _foregroundWatcher?.ReinstallHooks();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

            _mouseHook?.Dispose();
            _foregroundWatcher?.Dispose();
            _trayManager?.Dispose();
            StaIconWorker.Instance.Dispose();
            StaThumbnailWorker.Instance.Dispose();

            if (_singleInstanceMutex != null)
            {
                try
                {
                    _singleInstanceMutex.ReleaseMutex();
                }
                catch { }
                _singleInstanceMutex.Dispose();
            }

            base.OnExit(e);
        }
    }
}
