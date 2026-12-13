using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FolderPeek.Services;

namespace FolderPeek.UI.Controls
{
    public partial class FileGridItem : UserControl
    {
        public static readonly DependencyProperty ItemModelProperty =
            DependencyProperty.Register(nameof(ItemModel), typeof(PeekItemModel), typeof(FileGridItem), new PropertyMetadata(null, OnModelChanged));

        public PeekItemModel? ItemModel
        {
            get => (PeekItemModel?)GetValue(ItemModelProperty);
            set => SetValue(ItemModelProperty, value);
        }

        private bool _pendingCloseAfterExecute = false;
        private DispatcherTimer? _delayedCloseTimer;

        public event Action<PeekItemModel>? ItemHovered;
        public event Action? ItemUnhovered;
        public event Action? ItemExecuted;
        public event Action? EllipsisClicked;

        private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FileGridItem item && e.NewValue is PeekItemModel model)
            {
                item.DataContext = model;
            }
        }

        public FileGridItem()
        {
            InitializeComponent();
        }

        private void ItemBorder_MouseEnter(object sender, MouseEventArgs e)
        {
            ItemBorder.Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255));
            if (ItemModel != null)
            {
                ItemHovered?.Invoke(ItemModel);
            }
        }

        private void ItemBorder_MouseLeave(object sender, MouseEventArgs e)
        {
            ItemBorder.Background = Brushes.Transparent;
            ItemUnhovered?.Invoke();
        }

        private void ItemBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ItemModel == null) return;

            if (ItemModel.IsEllipsis)
            {
                if (e.ClickCount == 1)
                {
                    EllipsisClicked?.Invoke();
                }
                return;
            }

            // 双击执行
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = ItemModel.FullPath,
                        UseShellExecute = true,
                        WorkingDirectory = ItemModel.IsDirectory
                            ? ItemModel.FullPath
                            : (Path.GetDirectoryName(ItemModel.FullPath) ?? string.Empty)
                    };
                    Process.Start(psi);

                    // 等待 MouseLeftButtonUp 或 40ms 延迟后再隐窗，防止 MouseUp 穿透至底层桌面引发误选或误点击
                    SchedulePostExecuteClose();
                }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    // 用户在 UAC 弹窗主动取消（ERROR_CANCELLED = 1223），静默忽略
                }
                catch
                {
                    // 其他不可启动异常静默防崩溃
                }
            }
        }

        private void ItemBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_pendingCloseAfterExecute)
            {
                e.Handled = true;
                CompletePendingClose();
            }
        }

        private void SchedulePostExecuteClose()
        {
            _pendingCloseAfterExecute = true;

            _delayedCloseTimer?.Stop();
            _delayedCloseTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(40)
            };
            _delayedCloseTimer.Tick += (s, args) => CompletePendingClose();
            _delayedCloseTimer.Start();
        }

        private void CompletePendingClose()
        {
            _delayedCloseTimer?.Stop();
            _delayedCloseTimer = null;

            if (!_pendingCloseAfterExecute) return;
            _pendingCloseAfterExecute = false;
            ItemExecuted?.Invoke();
        }
    }
}
