using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public class MouseHookService : IDisposable
    {
        private readonly Win32.HookProc _proc;
        private readonly Dispatcher _uiDispatcher;
        private readonly object _hookLock = new();

        private Thread? _hookThread;
        private uint _hookThreadId = 0;
        private IntPtr _hHook = IntPtr.Zero;
        private bool _isDisposed = false;

        private readonly DispatcherTimer _hoverTimer;
        private readonly DispatcherTimer _exitGraceTimer;

        private Point _lastMousePos;
        private long _currentRequestId = 0;
        private CancellationTokenSource? _activeHoverCts;
        private readonly object _ctsLock = new();

        // 无锁合并鼠标移动坐标，避免高频移动打满 UI Dispatcher 队列
        private long _latestMovePackedPt = 0;
        private int _moveDispatchPending = 0;

        private Rect _activeSafeHull = Rect.Empty;
        private Rect _activeWindowRect = Rect.Empty;
        private bool _isWindowVisible = false;
        private volatile bool _isEnabled = true;
        private string? _currentFolderPath = null;

        public event Action<DesktopTargetInfo>? ShowRequested;
        public event Action? HideRequested;

        public bool IsEnabled
        {
            get => _isEnabled;
            set
            {
                _isEnabled = value;
                if (!value)
                {
                    InvalidatePendingHover();
                    HideRequested?.Invoke();
                }
            }
        }

        public MouseHookService()
        {
            _uiDispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
            _proc = HookCallback;

            _hoverTimer = new DispatcherTimer(DispatcherPriority.Normal, _uiDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(160)
            };
            _hoverTimer.Tick += HoverTimer_Tick;

            _exitGraceTimer = new DispatcherTimer(DispatcherPriority.Normal, _uiDispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _exitGraceTimer.Tick += (s, e) =>
            {
                CloseActiveWindow();
            };

            StartHookThread();
        }

        private void StartHookThread()
        {
            lock (_hookLock)
            {
                if (_isDisposed || _hookThread != null) return;

                using var readyEvent = new ManualResetEventSlim(false);
                _hookThread = new Thread(() => HookThreadMain(readyEvent))
                {
                    IsBackground = true,
                    Name = "FolderPeek_MouseHookThread"
                };
                _hookThread.SetApartmentState(ApartmentState.STA);
                _hookThread.Start();
                readyEvent.Wait(2000);
            }
        }

        private void HookThreadMain(ManualResetEventSlim readyEvent)
        {
            _hookThreadId = Win32.GetCurrentThreadId();
            IntPtr installedHook = IntPtr.Zero;

            try
            {
                using var curProcess = Process.GetCurrentProcess();
                using var curModule = curProcess.MainModule;
                IntPtr hModule = Win32.GetModuleHandle(curModule?.ModuleName);
                installedHook = Win32.SetWindowsHookEx(Win32.WH_MOUSE_LL, _proc, hModule, 0);
                _hHook = installedHook;

                if (installedHook != IntPtr.Zero)
                {
                    // 强制系统立即创建线程消息队列，防止后续立即 StopHookThread 时 PostThreadMessage(WM_QUIT) 丢失
                    Win32.PeekMessage(out _, IntPtr.Zero, 0, 0, Win32.PM_NOREMOVE);
                }
            }
            catch
            {
                _hHook = IntPtr.Zero;
            }
            finally
            {
                readyEvent.Set();
            }

            if (installedHook == IntPtr.Zero) return;

            try
            {
                while (Win32.GetMessage(out Win32.MSG msg, IntPtr.Zero, 0, 0) > 0)
                {
                    Win32.TranslateMessage(ref msg);
                    Win32.DispatchMessage(ref msg);
                }
            }
            finally
            {
                IntPtr remaining = Interlocked.Exchange(ref _hHook, IntPtr.Zero);
                if (remaining != IntPtr.Zero)
                {
                    Win32.UnhookWindowsHookEx(remaining);
                }
            }
        }

        private void StopHookThread()
        {
            lock (_hookLock)
            {
                IntPtr hHook = Interlocked.Exchange(ref _hHook, IntPtr.Zero);
                if (hHook != IntPtr.Zero)
                {
                    Win32.UnhookWindowsHookEx(hHook);
                }

                uint threadId = _hookThreadId;
                if (threadId != 0)
                {
                    Win32.PostThreadMessage(threadId, Win32.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
                }

                if (_hookThread != null && _hookThread != Thread.CurrentThread)
                {
                    _hookThread.Join(1000);
                }

                _hookThread = null;
                _hookThreadId = 0;
            }
        }

        public void ReinstallHooks()
        {
            if (!_uiDispatcher.CheckAccess())
            {
                _uiDispatcher.Invoke(ReinstallHooks);
                return;
            }

            lock (_hookLock)
            {
                if (_isDisposed) return;
                StopHookThread();
                ResetStateOnUiThread();

                if (_isEnabled)
                {
                    StartHookThread();
                }
            }
        }

        private void CancelAndDisposeHoverCts()
        {
            lock (_ctsLock)
            {
                if (_activeHoverCts != null)
                {
                    try { _activeHoverCts.Cancel(); } catch { }
                    try { _activeHoverCts.Dispose(); } catch { }
                    _activeHoverCts = null;
                }
            }
        }

        public void InvalidatePendingHover()
        {
            Interlocked.Increment(ref _currentRequestId);
            CancelAndDisposeHoverCts();

            if (_uiDispatcher.CheckAccess())
            {
                ResetStateOnUiThread();
            }
            else
            {
                _uiDispatcher.BeginInvoke(DispatcherPriority.Send, new Action(ResetStateOnUiThread));
            }
        }

        private void ResetStateOnUiThread()
        {
            _hoverTimer.Stop();
            _exitGraceTimer.Stop();
            _isWindowVisible = false;
            _activeSafeHull = Rect.Empty;
            _activeWindowRect = Rect.Empty;
            _currentFolderPath = null;
        }

        private void CloseActiveWindow()
        {
            _exitGraceTimer.Stop();
            _isWindowVisible = false;
            _activeSafeHull = Rect.Empty;
            _activeWindowRect = Rect.Empty;
            _currentFolderPath = null;
            HideRequested?.Invoke();
        }

        public void SetWindowVisibleState(bool visible, Rect folderPhysicalRect, Rect windowPhysicalRect, string? folderPath = null)
        {
            _isWindowVisible = visible;
            if (visible)
            {
                _exitGraceTimer.Stop();
                _activeWindowRect = windowPhysicalRect;
                _currentFolderPath = folderPath;

                // 只有当窗体物理矩形有效（>10px）时才做融合，防止 (0,0) 膨胀导致安全区覆盖全屏
                if (windowPhysicalRect.Width > 10 && windowPhysicalRect.Height > 10 && folderPhysicalRect.Width > 5)
                {
                    var hull = Rect.Union(folderPhysicalRect, windowPhysicalRect);
                    hull.Inflate(6.0, 6.0);
                    _activeSafeHull = hull;
                }
                else
                {
                    var hull = folderPhysicalRect;
                    hull.Inflate(12.0, 12.0);
                    _activeSafeHull = hull;
                }
            }
            else
            {
                _activeSafeHull = Rect.Empty;
                _activeWindowRect = Rect.Empty;
                _currentFolderPath = null;
                _exitGraceTimer.Stop();
            }
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && _isEnabled)
            {
                int msg = wParam.ToInt32();

                if (msg == Win32.WM_MOUSEMOVE)
                {
                    var hookStruct = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
                    long packed = ((long)hookStruct.pt.X << 32) | (uint)hookStruct.pt.Y;
                    Interlocked.Exchange(ref _latestMovePackedPt, packed);

                    if (Interlocked.CompareExchange(ref _moveDispatchPending, 1, 0) == 0)
                    {
                        _uiDispatcher.BeginInvoke(DispatcherPriority.Input, new Action(ProcessPendingMouseMove));
                    }
                }
                else if (msg == Win32.WM_LBUTTONDOWN || msg == Win32.WM_RBUTTONDOWN)
                {
                    var hookStruct = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
                    var clickPt = new Point(hookStruct.pt.X, hookStruct.pt.Y);
                    _uiDispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => HandleMouseDown(clickPt)));
                }
                else if (msg == Win32.WM_LBUTTONUP)
                {
                    var hookStruct = Marshal.PtrToStructure<Win32.MSLLHOOKSTRUCT>(lParam);
                    var upPt = new Point(hookStruct.pt.X, hookStruct.pt.Y);
                    _uiDispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => HandleLeftButtonUp(upPt)));
                }
            }

            return Win32.CallNextHookEx(_hHook, nCode, wParam, lParam);
        }

        private void ProcessPendingMouseMove()
        {
            Interlocked.Exchange(ref _moveDispatchPending, 0);
            if (!_isEnabled) return;

            long packed = Interlocked.Read(ref _latestMovePackedPt);
            int x = (int)(packed >> 32);
            int y = (int)packed;
            var currentPt = new Point(x, y);

            // 1. 若悬浮窗可见且光标已进入悬浮窗物理矩形内，直接维持显示并禁止启动/重置 _hoverTimer
            if (_isWindowVisible && !_activeWindowRect.IsEmpty && _activeWindowRect.Contains(currentPt))
            {
                _exitGraceTimer.Stop();
                _hoverTimer.Stop();
                return;
            }

            // 2. 若窗口可见但光标位于桌面图标与窗口之间（安全凸包内），暂停退出倒计时；
            // 若已移出凸包但鼠标左键正处于按住状态（如拖拽 4px 滚动条偏出边界），暂缓启动宽限计时器
            if (_isWindowVisible && !_activeSafeHull.IsEmpty)
            {
                if (_activeSafeHull.Contains(currentPt))
                {
                    _exitGraceTimer.Stop();
                }
                else if ((Win32.GetAsyncKeyState(Win32.VK_LBUTTON) & 0x8000) != 0)
                {
                    _exitGraceTimer.Stop();
                }
                else if (!_exitGraceTimer.IsEnabled)
                {
                    _exitGraceTimer.Start();
                }
            }

            // 3. 悬停检测（4px 移动容差）
            if (Math.Abs(currentPt.X - _lastMousePos.X) > 4 || Math.Abs(currentPt.Y - _lastMousePos.Y) > 4)
            {
                _lastMousePos = currentPt;
                _hoverTimer.Stop();
                _hoverTimer.Start();
            }
        }

        private void HandleMouseDown(Point clickPt)
        {
            if (!_isEnabled || !_isWindowVisible) return;

            if (!_activeWindowRect.Contains(clickPt))
            {
                CloseActiveWindow();
            }
        }

        private void HandleLeftButtonUp(Point upPt)
        {
            if (!_isEnabled || !_isWindowVisible || _activeSafeHull.IsEmpty) return;

            if (!_activeSafeHull.Contains(upPt) && !_exitGraceTimer.IsEnabled)
            {
                _exitGraceTimer.Start();
            }
        }

        private static bool ShouldSuppressHover()
        {
            // 1. 拖拽与框选抑制
            bool isMouseDown = (Win32.GetAsyncKeyState(Win32.VK_LBUTTON) & 0x8000) != 0 ||
                               (Win32.GetAsyncKeyState(Win32.VK_RBUTTON) & 0x8000) != 0;
            if (isMouseDown) return true;

            // 2. 前台窗口检查：右键菜单、现代系统弹出面板、同屏真全屏应用避让
            IntPtr fgHwnd = Win32.GetForegroundWindow();
            if (fgHwnd != IntPtr.Zero)
            {
                var sb = new StringBuilder(256);
                Win32.GetClassName(fgHwnd, sb, 256);
                string fgClass = sb.ToString();

                if (fgClass == "#32768" ||
                    fgClass == "Xaml_WindowedPopupClass" ||
                    fgClass == "Windows.UI.Core.CoreWindow" ||
                    fgClass == "XamlExplorerHostIslandWindow" ||
                    fgClass == "TopLevelWindowForOverflowXamlIsland")
                {
                    return true;
                }

                if (fgClass != "Progman" &&
                    fgClass != "WorkerW" &&
                    fgClass != "Shell_TrayWnd" &&
                    fgClass != "Shell_SecondaryTrayWnd")
                {
                    if (Win32.IsWindowVisible(fgHwnd) &&
                        !Win32.IsZoomed(fgHwnd) &&
                        (Win32.GetWindowLongPtr(fgHwnd, Win32.GWL_STYLE).ToInt64() & Win32.WS_CAPTION) != Win32.WS_CAPTION &&
                        Win32.GetWindowRect(fgHwnd, out Win32.RECT fgRect))
                    {
                        Win32.GetCursorPos(out var curPt);
                        IntPtr cursorMon = Win32.MonitorFromPoint(curPt, Win32.MONITOR_DEFAULTTONEAREST);
                        IntPtr fgMon = Win32.MonitorFromWindow(fgHwnd, Win32.MONITOR_DEFAULTTONEAREST);

                        // 仅当前台窗口与当前鼠标光标处于同一显示器时才执行全屏避让
                        if (fgMon != IntPtr.Zero && fgMon == cursorMon)
                        {
                            var mi = new Win32.MONITORINFO { cbSize = Marshal.SizeOf<Win32.MONITORINFO>() };
                            if (Win32.GetMonitorInfo(fgMon, ref mi))
                            {
                                if (fgRect.Left <= mi.rcMonitor.Left &&
                                    fgRect.Top <= mi.rcMonitor.Top &&
                                    fgRect.Right >= mi.rcMonitor.Right &&
                                    fgRect.Bottom >= mi.rcMonitor.Bottom)
                                {
                                    return true;
                                }
                            }
                        }
                    }
                }
            }

            // 3. 桌面 F2 重命名编辑框检查：仅当存在且真正可见时才避让
            IntPtr progman = Win32.FindWindow("Progman", null);
            IntPtr shellView = Win32.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
            if (shellView == IntPtr.Zero)
            {
                IntPtr workerW = Win32.FindWindow("WorkerW", null);
                shellView = Win32.FindWindowEx(workerW, IntPtr.Zero, "SHELLDLL_DefView", null);
            }
            if (shellView != IntPtr.Zero)
            {
                IntPtr editHwnd = Win32.FindWindowEx(shellView, IntPtr.Zero, "Edit", null);
                if (editHwnd != IntPtr.Zero && Win32.IsWindowVisible(editHwnd)) return true;
            }

            return false;
        }

        private void HoverTimer_Tick(object? sender, EventArgs e)
        {
            _hoverTimer.Stop();
            if (!_isEnabled) return;

            // 光标位于可见悬浮窗内部时，禁止触发桌面图标识别与关闭逻辑
            if (_isWindowVisible && !_activeWindowRect.IsEmpty)
            {
                Win32.GetCursorPos(out var curPos);
                var physicalCur = new Point(curPos.X, curPos.Y);
                if (_activeWindowRect.Contains(physicalCur) || _activeWindowRect.Contains(_lastMousePos))
                {
                    _exitGraceTimer.Stop();
                    return;
                }
            }

            if (ShouldSuppressHover()) return;

            // 跨图标移动防闪烁：在发起新解析前暂停正在倒计时的退出宽限计时器，并取消上一个在途扫描 CTS
            if (_exitGraceTimer.IsEnabled)
            {
                _exitGraceTimer.Stop();
            }

            CancelAndDisposeHoverCts();
            var hoverCts = new CancellationTokenSource();
            lock (_ctsLock)
            {
                _activeHoverCts = hoverCts;
            }
            CancellationToken hoverToken = hoverCts.Token;

            long requestId = Interlocked.Increment(ref _currentRequestId);
            Point targetPt = _lastMousePos;

            _ = Task.Run(() =>
            {
                if (hoverToken.IsCancellationRequested) return;
                var result = ShellItemResolver.ResolveAtPoint(targetPt, hoverToken);
                if (hoverToken.IsCancellationRequested) return;

                _uiDispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_isEnabled ||
                        hoverToken.IsCancellationRequested ||
                        requestId != Interlocked.Read(ref _currentRequestId))
                    {
                        return;
                    }

                    Win32.GetCursorPos(out var cur);
                    var curPoint = new Point(cur.X, cur.Y);

                    if (result == null || !result.PhysicalBoundingRect.Contains(curPoint))
                    {
                        // 保护 8 DIP 安全间隙停顿：仅当物理光标已位于 _activeSafeHull 外部时才调用 CloseActiveWindow()
                        if (_isWindowVisible && (_activeSafeHull.IsEmpty || !_activeSafeHull.Contains(curPoint)))
                        {
                            CloseActiveWindow();
                        }
                        return;
                    }

                    if (!_isWindowVisible || !string.Equals(_currentFolderPath, result.FolderPath, StringComparison.OrdinalIgnoreCase))
                    {
                        result.CancellationToken = hoverToken;
                        ShowRequested?.Invoke(result);
                    }
                }));
            });
        }

        public void Dispose()
        {
            lock (_hookLock)
            {
                if (_isDisposed) return;
                _isDisposed = true;
                CancelAndDisposeHoverCts();
                StopHookThread();
                _hoverTimer.Stop();
                _exitGraceTimer.Stop();
            }
        }
    }
}
