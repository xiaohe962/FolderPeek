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
        private CancellationTokenSource? _itemLoadCts;

        public string FullPath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public bool IsEllipsis { get; set; }
        public bool IsCloudPlaceholder { get; set; }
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

        public void CancelPendingIconLoad()
        {
            var cts = Interlocked.Exchange(ref _itemLoadCts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }

            if (Volatile.Read(ref _iconLoadState) == 1)
            {
                Interlocked.Exchange(ref _iconLoadState, 0);
            }
        }

        public async void EnsureIconLoadedAsync()
        {
            if (IsEllipsis || _icon != null || LoadToken.IsCancellationRequested) return;
            if (Interlocked.CompareExchange(ref _iconLoadState, 1, 0) != 0) return;

            CancellationTokenSource? linkedCts = null;
            try
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(LoadToken);
                var oldCts = Interlocked.Exchange(ref _itemLoadCts, linkedCts);
                if (oldCts != null)
                {
                    try { oldCts.Cancel(); } catch { }
                    try { oldCts.Dispose(); } catch { }
                }

                CancellationToken token = linkedCts.Token;
                var loaded = await SafeIconService.GetFileIconAsync(FullPath, IsDirectory, IsCloudPlaceholder, token);
                if (loaded != null && !token.IsCancellationRequested)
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
                if (linkedCts != null)
                {
                    Interlocked.CompareExchange(ref _itemLoadCts, null, linkedCts);
                    try { linkedCts.Dispose(); } catch { }
                }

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
