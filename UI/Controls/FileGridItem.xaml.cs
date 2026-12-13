using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FolderPeek.Models;

namespace FolderPeek.UI.Controls
{
    public partial class FileGridItem : UserControl
    {
        public static readonly DependencyProperty ItemModelProperty =
            DependencyProperty.Register(nameof(ItemModel), typeof(PeekItemModel), typeof(FileGridItem), new PropertyMetadata(null, OnModelChanged));

        public static readonly RoutedEvent ItemHoveredEvent =
            EventManager.RegisterRoutedEvent(nameof(ItemHovered), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(FileGridItem));

        public static readonly RoutedEvent ItemUnhoveredEvent =
            EventManager.RegisterRoutedEvent(nameof(ItemUnhovered), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(FileGridItem));

        public static readonly RoutedEvent ItemExecutedEvent =
            EventManager.RegisterRoutedEvent(nameof(ItemExecuted), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(FileGridItem));

        public static readonly RoutedEvent EllipsisClickedEvent =
            EventManager.RegisterRoutedEvent(nameof(EllipsisClicked), RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(FileGridItem));

        public PeekItemModel? ItemModel
        {
            get => (PeekItemModel?)GetValue(ItemModelProperty);
            set => SetValue(ItemModelProperty, value);
        }

        public event RoutedEventHandler ItemHovered
        {
            add => AddHandler(ItemHoveredEvent, value);
            remove => RemoveHandler(ItemHoveredEvent, value);
        }

        public event RoutedEventHandler ItemUnhovered
        {
            add => AddHandler(ItemUnhoveredEvent, value);
            remove => RemoveHandler(ItemUnhoveredEvent, value);
        }

        public event RoutedEventHandler ItemExecuted
        {
            add => AddHandler(ItemExecutedEvent, value);
            remove => RemoveHandler(ItemExecutedEvent, value);
        }

        public event RoutedEventHandler EllipsisClicked
        {
            add => AddHandler(EllipsisClickedEvent, value);
            remove => RemoveHandler(EllipsisClickedEvent, value);
        }

        private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FileGridItem item)
            {
                item.ItemBorder.Background = Brushes.Transparent;

                if (e.NewValue is PeekItemModel model)
                {
                    item.DataContext = model;
                    item.Visibility = Visibility.Visible;
                    // 进入可视区绑定时按需异步加载图标，杜绝回收复用引发串图
                    model.EnsureIconLoadedAsync();
                }
                else
                {
                    item.DataContext = null;
                    item.Visibility = Visibility.Collapsed;
                }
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
                RaiseEvent(new RoutedEventArgs(ItemHoveredEvent, this));
            }
        }

        private void ItemBorder_MouseLeave(object sender, MouseEventArgs e)
        {
            ItemBorder.Background = Brushes.Transparent;
            RaiseEvent(new RoutedEventArgs(ItemUnhoveredEvent, this));
        }

        private void ItemBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ItemModel == null) return;

            if (ItemModel.IsEllipsis)
            {
                if (e.ClickCount == 1)
                {
                    e.Handled = true;
                    RaiseEvent(new RoutedEventArgs(EllipsisClickedEvent, this));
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

                    // 通知顶层 PeekWindow 进入“等待 MouseUp / 250ms 兜底”防穿透隐窗状态
                    RaiseEvent(new RoutedEventArgs(ItemExecutedEvent, this));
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
            // 留给顶层 PeekWindow.PreviewMouseLeftButtonUp 统一收口防穿透闭合
        }
    }
}
