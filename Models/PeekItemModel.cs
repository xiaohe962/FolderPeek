using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Media;
using FolderPeek.Services;

namespace FolderPeek.Models
{
    public class PeekItemModel : INotifyPropertyChanged
    {
        private ImageSource? _icon;
        private int _iconLoadState = 0; // 0 = 未加载, 1 = 加载中, 2 = 已完成

        public string FullPath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public bool IsEllipsis { get; set; }
        public long FileSize { get; set; }
        public DateTime LastWriteTime { get; set; }
        public CancellationToken LoadToken { get; set; } = CancellationToken.None;

        public ImageSource? Icon
        {
            get => _icon;
            set
            {
                if (!ReferenceEquals(_icon, value))
                {
                    _icon = value;
                    OnPropertyChanged();
                }
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        public async void EnsureIconLoadedAsync()
        {
            if (IsEllipsis || _icon != null || LoadToken.IsCancellationRequested) return;
            if (Interlocked.CompareExchange(ref _iconLoadState, 1, 0) != 0) return;

            try
            {
                var loaded = await SafeIconService.GetFileIconAsync(FullPath, IsDirectory, LoadToken);
                if (loaded != null && !LoadToken.IsCancellationRequested)
                {
                    var disp = Application.Current?.Dispatcher;
                    if (disp != null && !disp.CheckAccess())
                    {
                        await disp.InvokeAsync(() => Icon = loaded);
                    }
                    else
                    {
                        Icon = loaded;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                Interlocked.Exchange(ref _iconLoadState, _icon != null ? 2 : 0);
            }
        }

        public string FormattedInfo
        {
            get
            {
                if (IsEllipsis) return "点击展开完整列表 / 双击打开原文件夹";
                if (IsDirectory) return $"文件夹 • 修改于 {LastWriteTime:yyyy-MM-dd HH:mm}";
                return $"{FormatBytes(FileSize)} • 修改于 {LastWriteTime:yyyy-MM-dd HH:mm}";
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb:F1} KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return $"{mb:F1} MB";
            double gb = mb / 1024.0;
            return $"{gb:F1} GB";
        }
    }
}
