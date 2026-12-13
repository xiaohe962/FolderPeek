using System;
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

        public event RoutedEventHandler EllipsisClicked
        {
            add => AddHandler(EllipsisClickedEvent, value);
            remove => RemoveHandler(EllipsisClickedEvent, value);
        }

        private static void OnModelChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is FileGridItem item)
            {
                // 容器回收复用解绑旧模型时，若旧项尚未加载完成则立刻取消其按项 CTS，防止快速滚动队列雪崩
                if (e.OldValue is PeekItemModel oldModel && !ReferenceEquals(oldModel, e.NewValue) && oldModel.Icon == null)
                {
                    oldModel.CancelPendingIconLoad();
                }

                item.ItemBorder.Background = Brushes.Transparent;

                if (e.NewValue is PeekItemModel model)
                {
                    // 仅改变内部 ItemBorder 的 DataContext，绝不覆盖 UserControl 自身的 DataContext
                    // 否则会破坏 DataTemplate 中 ItemModel="{Binding Item0}" 的源上下文引发二次置空折叠！
                    item.ItemBorder.DataContext = model;
                    item.Visibility = Visibility.Visible;
                    item.Opacity = 1.0;
                    model.EnsureIconLoadedAsync();
                }
                else
                {
                    item.ItemBorder.DataContext = null;
                    item.Visibility = Visibility.Collapsed;
                }
            }
        }

        public FileGridItem()
        {
            InitializeComponent();
            Visibility = Visibility.Visible;
            Opacity = 1.0;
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

            // 双击执行：委托顶层 PeekWindow 突破前台锁拉起目标进程并执行防穿透隐窗
            if (e.ClickCount == 2)
            {
                e.Handled = true;
                string workingDir = ItemModel.IsDirectory
                    ? ItemModel.FullPath
                    : (Path.GetDirectoryName(ItemModel.FullPath) ?? string.Empty);

                if (Window.GetWindow(this) is PeekWindow peekWindow)
                {
                    peekWindow.LaunchTargetWithForegroundGrant(ItemModel.FullPath, workingDir);
                }
            }
        }

        private void ItemBorder_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            // 由顶层 PeekWindow.PreviewMouseLeftButtonUp 统一闭合防穿透
        }
    }
}
