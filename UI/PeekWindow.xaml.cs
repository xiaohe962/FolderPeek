using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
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
        private RenderTier _renderTier = RenderTier.Tier1Win11Acrylic;
        private long _showSequence = 0;

        // 由 SetWindowPos 独占管理的真实物理位置与矩形缓存
        private Rect _currentWindowPhysicalRect = Rect.Empty;
        private int _expandAnchorPhysX = 0;
        private int _expandAnchorBottomPhysY = 0;

        // 防止点击按钮时 MouseDown 立即隐窗导致 MouseUp 穿透
        private bool _pendingButtonClose = false;
        private DispatcherTimer? _buttonCloseTimer;

        public event Action? WindowClosed;
        public event Action<DesktopTargetInfo, Rect>? WindowPositioned;

        public PeekWindow()
        {
            InitializeComponent();
            Loaded += (s, e) => ApplyDwmBackdrop();
            SizeChanged += PeekWindow_SizeChanged;
            OpenExplorerBtn.MouseLeftButtonUp += OpenExplorerBtn_MouseLeftButtonUp;
        }

        private void PeekWindow_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 当向上展开瀑布流拉伸高度时，通过 SetWindowPos 贴紧底边锚点向上平移，全程不碰 WPF Left/Top 属性
            if (_isExpandingWaterfall && _isFlippedUpward)
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    int curPhysH = (int)Math.Round(e.NewSize.Height * _dpiScaleY);
                    int newPhysY = _expandAnchorBottomPhysY - curPhysH;
                    Win32.SetWindowPos(
                        hwnd,
                        IntPtr.Zero,
                        _expandAnchorPhysX,
                        newPhysY,
                        0,
                        0,
                        Win32.SWP_NOACTIVATE | Win32.SWP_NOSIZE | Win32.SWP_NOZORDER);
                }
            }
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            var hwnd = new WindowInteropHelper(this).Handle;

            IntPtr exStyle = Win32.GetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE);
            exStyle = new IntPtr(exStyle.ToInt64() | Win32.WS_EX_NOACTIVATE | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW);
            Win32.SetWindowLongPtr(hwnd, Win32.GWL_EXSTYLE, exStyle);

            // 四道零白闪防线之 1：清除 Win32 窗口类背景画刷，防止系统用 COLOR_WINDOW（纯白）擦除背景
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
                    // Tier 2: 绝不调用 DwmExtendFrameIntoClientArea(-1) 与 SYSTEMBACKDROP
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
                    // Tier 3: Win10 / 关闭合成 / RDP，跳过所有 DWM 玻璃 API 与 SetWindowRgn 裁剪，采用 0px 直角边框 + #F21E1E1E 纯色底 + 1px #40FFFFFF 边框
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

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            // 四道零白闪防线之 2：拦截 WM_ERASEBKGND，禁止系统默认白色擦除（严禁拦截 WM_DPICHANGED）
            if (msg == Win32.WM_ERASEBKGND)
            {
                handled = true;
                return new IntPtr(1);
            }

            if (msg == Win32.WM_MOUSEACTIVATE)
            {
                handled = true;
                return new IntPtr(Win32.MA_NOACTIVATE);
            }

            if (msg == Win32.WM_MOUSEWHEEL)
            {
                if (WaterfallScrollViewer.Visibility == Visibility.Visible)
                {
                    int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    WaterfallScrollViewer.ScrollToVerticalOffset(WaterfallScrollViewer.VerticalOffset - (delta / 2.0));
                    handled = true;
                    return IntPtr.Zero;
                }
            }

            return IntPtr.Zero;
        }

        public async void ShowForTarget(DesktopTargetInfo target)
        {
            long seq = ++_showSequence;
            _currentTarget = target;
            _isExpandingWaterfall = false;

            // 1. 扫描当前文件夹内容（带联动取消令牌）
            var items = await FolderScanService.ScanPreviewItemsAsync(target.FolderPath, false, target.CancellationToken);
            if (seq != _showSequence || target.CancellationToken.IsCancellationRequested) return;

            // 2. 彻底解除 Height 上附着的一切动画时钟，归还属性赋值控制权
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

            // 3. 多屏异构 DPI 物理像素换算与安全钳位（不依赖窗口旧 DPI）
            Point centerPt = new Point(
                target.PhysicalBoundingRect.Left + target.PhysicalBoundingRect.Width / 2.0,
                target.PhysicalBoundingRect.Top + target.PhysicalBoundingRect.Height / 2.0);

            var monInfo = DpiHelper.GetMonitorDpiInfoFromPoint(centerPt);
            _dpiScaleX = monInfo.DpiScaleX;
            _dpiScaleY = monInfo.DpiScaleY;

            Rect folderDipRect = DpiHelper.PhysicalRectToDip(target.PhysicalBoundingRect, _dpiScaleX, _dpiScaleY);
            var placement = DpiHelper.CalculatePopupPlacement(folderDipRect, targetWidth, targetHeight, monInfo, 8.0);
            _isFlippedUpward = placement.IsFlippedUpward;

            // 4. 位置与尺寸权责分离：物理位置完全由 SetWindowPos 控制（绝不赋值 this.Left / this.Top）
            // 仅在 !IsVisible 时传 SWP_HIDEWINDOW，已显示时仅用 SWP_NOACTIVATE 直接平移防止闪断
            var hwnd = new WindowInteropHelper(this).EnsureHandle();
            uint swpFlags = Win32.SWP_NOACTIVATE | (!IsVisible ? Win32.SWP_HIDEWINDOW : 0u);
            Win32.SetWindowPos(
                hwnd,
                Win32.HWND_TOPMOST,
                placement.PhysX,
                placement.PhysY,
                placement.PhysWidth,
                placement.PhysHeight,
                swpFlags);

            // 仅赋值目标屏逻辑 DIP 尺寸（允许默认 WM_DPICHANGED 更新 HwndTarget 渲染矩阵）
            Width = targetWidth;
            Height = targetHeight;

            // 5. 四道零白闪防线之 3 & 4：保持 Opacity=1.0 并清除残留时钟，先同步 UpdateLayout 再 Show
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;
            UpdateLayout();
            Show();

            // 6. 读取并传递真实物理像素矩形给鼠标钩子，防止副屏缩放下点击误判为窗外点击
            var finalPhysicalRect = new Rect(placement.PhysX, placement.PhysY, placement.PhysWidth, placement.PhysHeight);
            if (Win32.GetWindowRect(hwnd, out Win32.RECT actualRect) && actualRect.Width > 10 && actualRect.Height > 10)
            {
                finalPhysicalRect = new Rect(actualRect.Left, actualRect.Top, actualRect.Width, actualRect.Height);
            }
            _currentWindowPhysicalRect = finalPhysicalRect;
            WindowPositioned?.Invoke(target, finalPhysicalRect);
        }

        private void PopulateGrid(List<PeekItemModel> items)
        {
            GridContainer.Children.Clear();
            foreach (var item in items)
            {
                var ctrl = new FileGridItem { ItemModel = item };
                ctrl.ItemHovered += OnItemHovered;
                ctrl.ItemUnhovered += OnItemUnhovered;
                ctrl.ItemExecuted += FadeOutAndClose;
                ctrl.EllipsisClicked += ExpandWaterfall;
                GridContainer.Children.Add(ctrl);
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

            var targetSnapshot = _currentTarget;
            var allItems = await FolderScanService.ScanPreviewItemsAsync(targetSnapshot.FolderPath, true, targetSnapshot.CancellationToken);
            if (_currentTarget != targetSnapshot || targetSnapshot.CancellationToken.IsCancellationRequested) return;

            WaterfallContainer.Children.Clear();
            foreach (var item in allItems)
            {
                var ctrl = new FileGridItem { ItemModel = item };
                ctrl.ItemHovered += OnItemHovered;
                ctrl.ItemUnhovered += OnItemUnhovered;
                ctrl.ItemExecuted += FadeOutAndClose;
                WaterfallContainer.Children.Add(ctrl);
            }

            GridContainer.Visibility = Visibility.Collapsed;
            WaterfallScrollViewer.ScrollToVerticalOffset(0);
            WaterfallScrollViewer.Visibility = Visibility.Visible;

            var hwnd = new WindowInteropHelper(this).Handle;
            var baseRect = _currentWindowPhysicalRect;
            if (hwnd != IntPtr.Zero && Win32.GetWindowRect(hwnd, out Win32.RECT winRect) && winRect.Width > 10)
            {
                baseRect = new Rect(winRect.Left, winRect.Top, winRect.Width, winRect.Height);
            }

            _expandAnchorPhysX = (int)Math.Round(baseRect.Left);
            _expandAnchorBottomPhysY = (int)Math.Round(baseRect.Bottom);

            double targetHeight = 350;
            double currentHeight = Height;

            var heightAnim = new DoubleAnimation(currentHeight, targetHeight, TimeSpan.FromMilliseconds(180));
            BeginAnimation(HeightProperty, heightAnim);

            int finalPhysHeight = Math.Max(1, (int)Math.Round(targetHeight * _dpiScaleY));
            int finalPhysY = _isFlippedUpward ? (_expandAnchorBottomPhysY - finalPhysHeight) : (int)Math.Round(baseRect.Top);
            var expandedPhysicalRect = new Rect(_expandAnchorPhysX, finalPhysY, baseRect.Width, finalPhysHeight);
            _currentWindowPhysicalRect = expandedPhysicalRect;
            WindowPositioned?.Invoke(targetSnapshot, expandedPhysicalRect);
        }

        public void FadeOutAndClose()
        {
            ++_showSequence;
            _buttonCloseTimer?.Stop();
            _pendingButtonClose = false;
            Hide();
            ResetViews();
            WindowClosed?.Invoke();
        }

        private void ResetViews()
        {
            BeginAnimation(HeightProperty, null);
            BeginAnimation(OpacityProperty, null);
            Opacity = 1.0;

            WaterfallScrollViewer.ScrollToVerticalOffset(0);
            GridContainer.Children.Clear();
            WaterfallContainer.Children.Clear();
            GridContainer.Visibility = Visibility.Collapsed;
            WaterfallScrollViewer.Visibility = Visibility.Collapsed;
            EmptyNoticeText.Visibility = Visibility.Collapsed;
        }

        private void OpenExplorerBtn_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (_currentTarget != null)
            {
                e.Handled = true;
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = _currentTarget.FolderPath,
                        UseShellExecute = true
                    });

                    // 延迟至 MouseLeftButtonUp 或 40ms 后隐藏，避免 MouseUp 穿透桌面
                    ScheduleButtonPostExecuteClose();
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    // 用户取消 UAC 提权（ERROR_CANCELLED）静默忽略
                }
                catch { }
            }
        }

        private void OpenExplorerBtn_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_pendingButtonClose)
            {
                e.Handled = true;
                CompleteButtonPendingClose();
            }
        }

        private void ScheduleButtonPostExecuteClose()
        {
            _pendingButtonClose = true;
            _buttonCloseTimer?.Stop();
            _buttonCloseTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(40)
            };
            _buttonCloseTimer.Tick += (s, args) => CompleteButtonPendingClose();
            _buttonCloseTimer.Start();
        }

        private void CompleteButtonPendingClose()
        {
            _buttonCloseTimer?.Stop();
            _buttonCloseTimer = null;

            if (!_pendingButtonClose) return;
            _pendingButtonClose = false;
            FadeOutAndClose();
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
