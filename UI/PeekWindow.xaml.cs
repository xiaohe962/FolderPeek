using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using FolderPeek.Models;
using FolderPeek.Native;
using FolderPeek.Services;
using FolderPeek.UI.Controls;

namespace FolderPeek.UI
{
    public partial class PeekWindow : Window
    {
        private enum RenderTier
        {
            Tier1Win11Acrylic,
            Tier2Win11SolidRound,
            Tier3LegacySolid
        }

        private DesktopTargetInfo? _currentTarget;
        private bool _isFlippedUpward = false;
        private bool _isExpandingWaterfall = false;
        private double _dpiScaleX = 1.0;
        private double _dpiScaleY = 1.0;
        private IntPtr _lastMonitorHandle = IntPtr.Zero;
        private Rect _currentMonitorWorkAreaPhysical = Rect.Empty;
        private RenderTier _renderTier = RenderTier.Tier1Win11Acrylic;
        private long _showSequence = 0;

        // 由 SetWindowPos 独占管理的真实物理矩形缓存
        private Rect _currentWindowPhysicalRect = Rect.Empty;

        // 统一防 MouseUp 穿透闭合控制
        private bool _pendingCloseAfterClick = false;
        private DispatcherTimer? _delayedCloseTimer;

        public event Action? WindowClosed;
        public event Action<DesktopTargetInfo, Rect>? WindowPositioned;

        public PeekWindow()
        {
            InitializeComponent();
            WindowStartupLocation = WindowStartupLocation.Manual;
            Loaded += (s, e) => ApplyDwmBackdrop();

            AddHandler(FileGridItem.ItemHoveredEvent, new RoutedEventHandler((s, e) =>
            {
                if (e.OriginalSource is FileGridItem item && item.ItemModel != null)
                {
                    OnItemHovered(item.ItemModel);
                }
            }));
            AddHandler(FileGridItem.ItemUnhoveredEvent, new RoutedEventHandler((s, e) => OnItemUnhovered()));
            AddHandler(FileGridItem.EllipsisClickedEvent, new RoutedEventHandler((s, e) => ExpandWaterfall()));

            PreviewMouseLeftButtonUp += PeekWindow_PreviewMouseLeftButtonUp;
        }

        public void RefreshDwmBackdrop()
        {
            ApplyDwmBackdrop();
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwnd = new WindowInteropHelper(this).Handle;

            IntPtr exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
            exStyle = new IntPtr(exStyle.ToInt64() | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW);
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, exStyle);

            // 四道零白闪防线之 1：清除 Win32 窗口类背景画刷
            IntPtr nullBrush = Win32.GetStockObject(Win32.NULL_BRUSH);
            Win32.SetClassLongPtr(hwnd, Win32.GCLP_HBRBACKGROUND, nullBrush);

            var source = HwndSource.FromHwnd(hwnd);
            source?.AddHook(WndProc);

            ApplyDwmBackdrop();
        }

        private void ApplyDwmBackdrop()
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            bool isCompositionEnabled = false;
            try
            {
                Win32.DwmIsCompositionEnabled(out isCompositionEnabled);
            }
            catch
            {
                isCompositionEnabled = false;
            }

            int build = Win32.GetWindowsBuildNumber();

            if (isCompositionEnabled && build >= 22621)
            {
                _renderTier = RenderTier.Tier1Win11Acrylic;
            }
            else if (isCompositionEnabled && build >= 22000)
            {
                _renderTier = RenderTier.Tier2Win11SolidRound;
            }
            else
            {
                _renderTier = RenderTier.Tier3LegacySolid;
            }

            try
            {
                var source = HwndSource.FromHwnd(hwnd);

                if (_renderTier == RenderTier.Tier1Win11Acrylic)
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x1E, 0x1E, 0x1E));
                    RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
                    RootBorder.CornerRadius = new CornerRadius(0);

                    if (source?.CompositionTarget != null)
                    {
                        source.CompositionTarget.BackgroundColor = Colors.Transparent;
                    }

                    var margins = new Win32.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
                    Win32.DwmExtendFrameIntoClientArea(hwnd, ref margins);

                    int backdrop = Win32.DWMSBT_TRANSIENTWINDOW;
                    Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int));

                    int corner = Win32.DWMWCP_ROUND;
                    Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                    int darkMode = 1;
                    Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                }
                else if (_renderTier == RenderTier.Tier2Win11SolidRound)
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1E, 0x1E, 0x1E));
                    RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
                    RootBorder.CornerRadius = new CornerRadius(0);

                    if (source?.CompositionTarget != null)
                    {
                        source.CompositionTarget.BackgroundColor = Color.FromRgb(0x1E, 0x1E, 0x1E);
                    }

                    int corner = Win32.DWMWCP_ROUND;
                    Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

                    int darkMode = 1;
                    Win32.DwmSetWindowAttribute(hwnd, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkMode, sizeof(int));
                }
                else
                {
                    Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x1E, 0x1E, 0x1E));
                    RootBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
                    RootBorder.CornerRadius = new CornerRadius(0);

                    if (source?.CompositionTarget != null)
                    {
                        source.CompositionTarget.BackgroundColor = Color.FromRgb(0x1E, 0x1E, 0x1E);
                    }
                }
            }
            catch { }
        }

        private ScrollViewer? GetWaterfallScrollViewer()
        {
            if (WaterfallItemsControl.Template == null) return null;
            WaterfallItemsControl.ApplyTemplate();
            return WaterfallItemsControl.Template.FindName("WaterfallScrollViewer", WaterfallItemsControl) as ScrollViewer;
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // 四道零白闪防线之 2：拦截 WM_ERASEBKGND（严禁拦截 WM_DPICHANGED）
            if (msg == Win32.WM_ERASEBKGND)
            {
                handled = true;
                return new IntPtr(1);
            }

            if (msg == Win32.WM_DWMCOMPOSITIONCHANGED)
            {
                ApplyDwmBackdrop();
            }

            if (msg == Win32.WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(Win32.MA_NOACTIVATE);
            }

            if (msg == Win32.WM_MOUSEWHEEL)
            {
                if (WaterfallItemsControl.Visibility == Visibility.Visible)
                {
                    var sv = GetWaterfallScrollViewer();
                    if (sv != null)
                    {
                        // 先强转为有符号 short 兼容精确触摸板和高分辨率滚轮增量
                        short delta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                        double offsetDelta = -(delta / 120.0) * 48.0;
                        sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset + offsetDelta));
                        handled = true;
                        return IntPtr.Zero;
                    }
                }
            }

            return IntPtr.Zero;
        }

        public async void ShowForTarget(DesktopTargetInfo target)
        {
            StopDelayedCloseTimer();

            long seq = ++_showSequence;
            _currentTarget = target;
            _isExpandingWaterfall = false;

            // 1. 扫描当前文件夹内容（带联动取消令牌）
            var items = await FolderScanService.ScanPreviewItemsAsync(target.FolderPath, false, target.CancellationToken);
            if (seq != _showSequence || target.CancellationToken.IsCancellationRequested) return;

            // 2. 异步扫描与图标预加载结束后二次校验瞬时物理光标，防止鼠标移走后弹出“幽灵浮窗”死锁
            Win32.GetCursorPos(out Win32.POINT curPt);
            var curPoint = new Point(curPt.X, curPt.Y);
            bool stillInTarget = target.PhysicalBoundingRect.Contains(curPoint) ||
                                 (IsVisible && !_currentWindowPhysicalRect.IsEmpty && _currentWindowPhysicalRect.Contains(curPoint));
            if (!IsStillValidOrInSafeHull(stillInTarget, target.PhysicalBoundingRect, curPoint))
            {
                FadeOutAndClose();
                return;
            }

            // 3. 彻底解除 Height 上附着的一切动画时钟
            BeginAnimation(HeightProperty, null);
            ResetViews();

            double targetWidth = 276;
            double targetHeight = 124;

            if (items.Count == 0)
            {
                EmptyNoticeText.Visibility = Visibility.Visible;
                targetWidth = 200;
                targetHeight = 82;
                InfoBarText.Text = target.FolderName;
            }
            else
            {
                GridContainer.Visibility = Visibility.Visible;
                PopulateGrid(items);

                int rowCount = (items.Count + 2) / 3;
                if (rowCount < 1) rowCount = 1;

                targetWidth = 276;
                targetHeight = rowCount * 74 + 50;

                InfoBarText.Text = $"{target.FolderName} (共 {items.Count} 项)";
            }

            // 4. 多屏异构 DPI 物理像素换算与安全钳位
            Point centerPt = new Point(
                target.PhysicalBoundingRect.Left + target.PhysicalBoundingRect.Width / 2.0,
                target.PhysicalBoundingRect.Top + target.PhysicalBoundingRect.Height / 2.0);

            var monInfo = DpiHelper.GetMonitorDpiInfoFromPoint(centerPt);
            _dpiScaleX = monInfo.DpiScaleX;
            _dpiScaleY = monInfo.DpiScaleY;
            _currentMonitorWorkAreaPhysical = monInfo.WorkAreaPhysical;
            _lastMonitorHandle = monInfo.MonitorHandle;

            Rect folderDipRect = DpiHelper.PhysicalRectToDip(target.PhysicalBoundingRect, _dpiScaleX, _dpiScaleY);
            var placement = DpiHelper.CalculatePopupPlacement(folderDipRect, targetWidth, targetHeight, monInfo, 8.0);
            _isFlippedUpward = placement.IsFlippedUpward;

            // 5. 干净的两步 SetWindowPos 定位（严禁赋值 this.Left / this.Top）：
            // 第一步：迁入目标显示器并放行 WM_DPICHANGED 更新 HwndTarget 渲染矩阵
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            uint hideFlag = !IsVisible ? Win32.SWP_HIDEWINDOW : 0u;
            Win32.SetWindowPos(
                hwnd,
                Win32.HWND_TOPMOST,
                placement.PhysX,
                placement.PhysY,
                placement.PhysWidth,
                placement.PhysHeight,
                Win32.SWP_NOACTIVATE | hideFlag);

            // 更新目标屏逻辑 DIP 尺寸并完成同步排版
            Width = targetWidth;
            Height = targetHeight;
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            UpdateLayout();

            // 第二步：Show() 前再次 SetWindowPos 钉死物理坐标与尺寸，防止首帧飞偏或 WM_DPICHANGED 二次覆盖
            Win32.SetWindowPos(
                hwnd,
                Win32.HWND_TOPMOST,
                placement.PhysX,
                placement.PhysY,
                placement.PhysWidth,
                placement.PhysHeight,
                Win32.SWP_NOACTIVATE | (!IsVisible ? Win32.SWP_HIDEWINDOW : 0u));

            Show();

            // 6. 读取并回传真实物理像素矩形给 MouseHookService
            var finalPhysicalRect = new Rect(placement.PhysX, placement.PhysY, placement.PhysWidth, placement.PhysHeight);
            if (Win32.GetWindowRect(hwnd, out Win32.RECT actualRect) && actualRect.Width > 10 && actualRect.Height > 10)
            {
                finalPhysicalRect = new Rect(actualRect.Left, actualRect.Top, actualRect.Width, actualRect.Height);
            }
            _currentWindowPhysicalRect = finalPhysicalRect;
            WindowPositioned?.Invoke(target, finalPhysicalRect);
        }

        private bool IsStillValidOrInSafeHull(bool alreadyValid, Rect targetIconRect, Point curPoint)
        {
            if (alreadyValid) return true;
            if (IsVisible && !_currentWindowPhysicalRect.IsEmpty && targetIconRect.Width > 5)
            {
                var hull = Rect.Union(targetIconRect, _currentWindowPhysicalRect);
                hull.Inflate(6.0, 6.0);
                return hull.Contains(curPoint);
            }
            return false;
        }

        private void PopulateGrid(List<PeekItemModel> items)
        {
            GridContainer.Children.Clear();
            foreach (var item in items)
            {
                GridContainer.Children.Add(new FileGridItem { ItemModel = item });
            }
        }

        private void OnItemHovered(PeekItemModel model)
        {
            InfoBarText.Text = $"{model.DisplayName} • {model.FormattedInfo}";
        }

        private void OnItemUnhovered()
        {
            if (_currentTarget != null)
            {
                InfoBarText.Text = _currentTarget.FolderName;
            }
        }

        private async void ExpandWaterfall()
        {
            if (_isExpandingWaterfall || _currentTarget == null) return;
            _isExpandingWaterfall = true;

            try
            {
                var targetSnapshot = _currentTarget;
                var allItems = await FolderScanService.ScanPreviewItemsAsync(targetSnapshot.FolderPath, true, targetSnapshot.CancellationToken);
                if (_currentTarget != targetSnapshot || targetSnapshot.CancellationToken.IsCancellationRequested)
                {
                    _isExpandingWaterfall = false;
                    return;
                }

                // 按每 3 项分组构建 ItemRow 行模型列表
                var rows = new List<ItemRow>((allItems.Count + 2) / 3);
                for (int i = 0; i < allItems.Count; i += 3)
                {
                    rows.Add(new ItemRow
                    {
                        Item0 = allItems[i],
                        Item1 = i + 1 < allItems.Count ? allItems[i + 1] : null,
                        Item2 = i + 2 < allItems.Count ? allItems[i + 2] : null
                    });
                }

                // 严格时序：先绑定 ItemsSource，再切换面板可见性，确保 VirtualizingStackPanel 获取有效 ViewportHeight
                WaterfallItemsControl.ItemsSource = rows;
                GridContainer.Visibility = Visibility.Collapsed;
                WaterfallItemsControl.Visibility = Visibility.Visible;

                double targetWidth = 276;
                double targetHeight = Math.Min(350, Math.Max(124, rows.Count * 74 + 50));

                var hwnd = new WindowInteropHelper(this).Handle;
                var curRect = _currentWindowPhysicalRect;
                if (hwnd != IntPtr.Zero && Win32.GetWindowRect(hwnd, out Win32.RECT winRect) && winRect.Width > 10)
                {
                    curRect = new Rect(winRect.Left, winRect.Top, winRect.Width, winRect.Height);
                }

                int physX = (int)Math.Round(curRect.Left);
                int currentPhysY = (int)Math.Round(curRect.Top);
                int anchorBottomPhysY = (int)Math.Round(curRect.Bottom);
                int targetPhysW = Math.Max(1, (int)Math.Round(targetWidth * _dpiScaleX));
                int targetPhysH = Math.Max(1, (int)Math.Round(targetHeight * _dpiScaleY));

                int marginPhys = (int)Math.Round(4.0 * _dpiScaleY);
                int workTop = (int)Math.Round(_currentMonitorWorkAreaPhysical.Top);
                int workBottom = (int)Math.Round(_currentMonitorWorkAreaPhysical.Bottom);

                int newPhysY;
                if (_isFlippedUpward)
                {
                    newPhysY = anchorBottomPhysY - targetPhysH;
                    if (workBottom > workTop && newPhysY < workTop + marginPhys)
                    {
                        newPhysY = workTop + marginPhys;
                    }
                }
                else
                {
                    newPhysY = currentPhysY;
                    if (workBottom > workTop && newPhysY + targetPhysH > workBottom - marginPhys)
                    {
                        newPhysY = Math.Max(workTop + marginPhys, workBottom - marginPhys - targetPhysH);
                    }
                }

                // 单步原子 SetWindowPos 一步落位并同步逻辑尺寸与排版
                if (hwnd != IntPtr.Zero)
                {
                    Win32.SetWindowPos(
                        hwnd,
                        Win32.HWND_TOPMOST,
                        physX,
                        newPhysY,
                        targetPhysW,
                        targetPhysH,
                        Win32.SWP_NOACTIVATE);
                }

                Width = targetWidth;
                Height = targetHeight;
                UpdateLayout();
                GetWaterfallScrollViewer()?.ScrollToVerticalOffset(0);

                var expandedPhysicalRect = new Rect(physX, newPhysY, targetPhysW, targetPhysH);
                if (hwnd != IntPtr.Zero && Win32.GetWindowRect(hwnd, out Win32.RECT actualRect) && actualRect.Width > 10)
                {
                    expandedPhysicalRect = new Rect(actualRect.Left, actualRect.Top, actualRect.Width, actualRect.Height);
                }

                _currentWindowPhysicalRect = expandedPhysicalRect;
                WindowPositioned?.Invoke(targetSnapshot, expandedPhysicalRect);
            }
            catch
            {
                _isExpandingWaterfall = false;
            }
        }

        public void OnDisplaySettingsChanged()
        {
            _lastMonitorHandle = IntPtr.Zero;
            FadeOutAndClose();
        }

        public void FadeOutAndClose()
        {
            ++_showSequence;
            StopDelayedCloseTimer();
            Hide();
            ResetViews();
            WindowClosed?.Invoke();
        }

        private void StopDelayedCloseTimer()
        {
            _delayedCloseTimer?.Stop();
            _delayedCloseTimer = null;
            _pendingCloseAfterClick = false;
        }

        private void ResetViews()
        {
            BeginAnimation(HeightProperty, null);
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;

            GetWaterfallScrollViewer()?.ScrollToVerticalOffset(0);
            GridContainer.Children.Clear();
            WaterfallItemsControl.ItemsSource = null;
            GridContainer.Visibility = Visibility.Collapsed;
            WaterfallItemsControl.Visibility = Visibility.Collapsed;
            EmptyNoticeText.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 突破 WS_EX_NOACTIVATE 前景锁拉起目标文件或文件夹，并在启动后延迟防穿透隐窗
        /// </summary>
        public void LaunchTargetWithForegroundGrant(string fullPath, string workingDirectory)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            IntPtr origExStyle = IntPtr.Zero;
            bool styleTemporarilyModified = false;

            try
            {
                Win32.AllowSetForegroundWindow(Win32.ASFW_ANY);

                if (hwnd != IntPtr.Zero)
                {
                    origExStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
                    long tempEx = origExStyle.ToInt64() & ~Win32.WS_EX_NOACTIVATE;
                    if (tempEx != origExStyle.ToInt64())
                    {
                        Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, new IntPtr(tempEx));
                        styleTemporarilyModified = true;
                    }
                    Win32.SetForegroundWindow(hwnd);
                    Win32.AllowSetForegroundWindow(Win32.ASFW_ANY);
                }

                Process.Start(new ProcessStartInfo
                {
                    FileName = fullPath,
                    UseShellExecute = true,
                    WorkingDirectory = workingDirectory
                });

                RequestCloseAfterLaunch();
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                // 用户取消 UAC 提权（ERROR_CANCELLED = 1223），静默忽略
            }
            catch
            {
            }
            finally
            {
                if (styleTemporarilyModified && hwnd != IntPtr.Zero)
                {
                    Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, origExStyle);
                }
            }
        }

        private void RequestCloseAfterLaunch()
        {
            _pendingCloseAfterClick = true;
            _delayedCloseTimer?.Stop();
            _delayedCloseTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(250)
            };
            _delayedCloseTimer.Tick += (s, args) => CompletePendingClose();
            _delayedCloseTimer.Start();
        }

        private void PeekWindow_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_pendingCloseAfterClick)
            {
                e.Handled = true;
                CompletePendingClose();
            }
        }

        private void CompletePendingClose()
        {
            StopDelayedCloseTimer();
            FadeOutAndClose();
        }

        private void OpenExplorerBtn_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_currentTarget != null)
            {
                e.Handled = true;
                LaunchTargetWithForegroundGrant(_currentTarget.FolderPath, _currentTarget.FolderPath);
            }
        }

        private void OpenExplorerBtn_MouseEnter(object sender, MouseEventArgs e)
        {
            OpenExplorerBtn.Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
        }

        private void OpenExplorerBtn_MouseLeave(object sender, MouseEventArgs e)
        {
            OpenExplorerBtn.Background = Brushes.Transparent;
        }
    }
}
