using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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
                    ItemExecuted?.Invoke(); // 拉起目标后立即触发主窗口收起，避免单实例应用滞留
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
    }
}
