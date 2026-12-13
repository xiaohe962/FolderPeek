using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public class StaShellWorker : IDisposable
    {
        private static readonly Lazy<StaShellWorker> _instance = new(() => new StaShellWorker());
        public static StaShellWorker Instance => _instance.Value;

        private enum WorkKind
        {
            Thumbnail,
            ShellIcon,
            ExtractIconIndex
        }

        private class WorkItem
        {
            public WorkKind Kind { get; init; }
            public required string FilePath { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public int IconIndex { get; init; }
            public CancellationToken Token { get; init; }
            public required TaskCompletionSource<BitmapSource?> Tcs { get; init; }
        }

        private readonly BlockingCollection<WorkItem> _queue = new();
        private readonly Thread _staThread;
        private volatile bool _isRunning = true;

        private StaShellWorker()
        {
            _staThread = new Thread(ProcessQueue)
            {
                IsBackground = true,
                Name = "FolderPeek_STA_ShellWorker"
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();
        }

        public Task<BitmapSource?> GetThumbnailAsync(string filePath, int width = 64, int height = 64, CancellationToken cancellationToken = default)
        {
            return EnqueueWorkAsync(new WorkItem
            {
                Kind = WorkKind.Thumbnail,
                FilePath = filePath,
                Width = width,
                Height = height,
                Token = cancellationToken,
                Tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously)
            }, cancellationToken);
        }

        public Task<BitmapSource?> GetShellIconAsync(string path, CancellationToken cancellationToken = default)
        {
            return EnqueueWorkAsync(new WorkItem
            {
                Kind = WorkKind.ShellIcon,
                FilePath = path,
                Token = cancellationToken,
                Tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously)
            }, cancellationToken);
        }

        public Task<BitmapSource?> ExtractIconExAsync(string filePath, int iconIndex, CancellationToken cancellationToken = default)
        {
            return EnqueueWorkAsync(new WorkItem
            {
                Kind = WorkKind.ExtractIconIndex,
                FilePath = filePath,
                IconIndex = iconIndex,
                Token = cancellationToken,
                Tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously)
            }, cancellationToken);
        }

        private async Task<BitmapSource?> EnqueueWorkAsync(WorkItem item, CancellationToken cancellationToken)
        {
            if (!_isRunning || cancellationToken.IsCancellationRequested)
            {
                return null;
            }

            try
            {
                _queue.Add(item);
            }
            catch (InvalidOperationException)
            {
                return null;
            }

            // 1.5 秒硬超时熔断 + 联动取消令牌监听
            try
            {
                var delayTask = Task.Delay(1500, cancellationToken);
                var completed = await Task.WhenAny(item.Tcs.Task, delayTask).ConfigureAwait(false);
                if (completed == item.Tcs.Task && item.Tcs.Task.IsCompletedSuccessfully)
                {
                    return item.Tcs.Task.Result;
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                // 悬停已取消或 CTS 已释放，静默返回 null
            }

            return null;
        }

        private void ProcessQueue()
        {
            while (_isRunning)
            {
                WorkItem? item = null;
                try
                {
                    item = _queue.Take();
                }
                catch (InvalidOperationException)
                {
                    break;
                }

                if (item == null) continue;

                // 出队执行前检查是否已被取消，避免无效请求阻塞队列
                if (item.Token.IsCancellationRequested)
                {
                    item.Tcs.TrySetResult(null);
                    continue;
                }

                BitmapSource? result = item.Kind switch
                {
                    WorkKind.Thumbnail => ExecuteThumbnail(item.FilePath, item.Width, item.Height),
                    WorkKind.ShellIcon => ExecuteShellIcon(item.FilePath),
                    WorkKind.ExtractIconIndex => ExecuteExtractIconEx(item.FilePath, item.IconIndex),
                    _ => null
                };

                item.Tcs.TrySetResult(result);
            }
        }

        private static BitmapSource? ExecuteThumbnail(string filePath, int width, int height)
        {
            object? shellItemObj = null;
            IntPtr hBitmap = IntPtr.Zero;

            try
            {
                int hr = ShellNative.SHCreateItemFromParsingName(
                    filePath,
                    IntPtr.Zero,
                    ShellNative.IID_IShellItemImageFactory,
                    out shellItemObj);

                if (hr == 0 && shellItemObj is ShellNative.IShellItemImageFactory factory)
                {
                    var size = new ShellNative.SIZE(width, height);
                    // 强制开启 SIIGBF_INCACHEONLY (0x10)，只读本地缩略图缓存，严禁云端水合下载
                    var flags = ShellNative.SIIGBF.SIIGBF_THUMBNAILONLY |
                                ShellNative.SIIGBF.SIIGBF_BIGGERSIZEOK |
                                ShellNative.SIIGBF.SIIGBF_INCACHEONLY;

                    int imgHr = factory.GetImage(size, flags, out hBitmap);
                    if (imgHr == 0 && hBitmap != IntPtr.Zero)
                    {
                        var bs = Imaging.CreateBitmapSourceFromHBitmap(
                            hBitmap,
                            IntPtr.Zero,
                            Int32Rect.Empty,
                            BitmapSizeOptions.FromEmptyOptions());
                        bs.Freeze();
                        return bs;
                    }
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hBitmap != IntPtr.Zero)
                {
                    Win32.DeleteObject(hBitmap);
                }

                if (shellItemObj != null)
                {
                    try { Marshal.ReleaseComObject(shellItemObj); } catch { }
                }
            }

            return null;
        }

        private static BitmapSource? ExecuteShellIcon(string path)
        {
            var shinfo = new ShellNative.SHFILEINFO();
            uint flags = ShellNative.SHGFI_ICON | ShellNative.SHGFI_LARGEICON;

            try
            {
                IntPtr res = ShellNative.SHGetFileInfo(
                    path,
                    0,
                    ref shinfo,
                    (uint)Marshal.SizeOf(shinfo),
                    flags);

                if (res == IntPtr.Zero || shinfo.hIcon == IntPtr.Zero)
                {
                    return null;
                }

                var bs = Imaging.CreateBitmapSourceFromHIcon(
                    shinfo.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze();
                return bs;
            }
            catch
            {
                return null;
            }
            finally
            {
                if (shinfo.hIcon != IntPtr.Zero)
                {
                    Win32.DestroyIcon(shinfo.hIcon);
                }
            }
        }

        private static BitmapSource? ExecuteExtractIconEx(string filePath, int iconIndex)
        {
            IntPtr hIconLarge = IntPtr.Zero;
            IntPtr hIconSmall = IntPtr.Zero;

            try
            {
                uint count = ShellNative.ExtractIconEx(filePath, iconIndex, out hIconLarge, out hIconSmall, 1);
                if (count > 0 && hIconLarge != IntPtr.Zero)
                {
                    var bs = Imaging.CreateBitmapSourceFromHIcon(
                        hIconLarge,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    return bs;
                }
            }
            catch
            {
                return null;
            }
            finally
            {
                if (hIconLarge != IntPtr.Zero) Win32.DestroyIcon(hIconLarge);
                if (hIconSmall != IntPtr.Zero) Win32.DestroyIcon(hIconSmall);
            }

            return null;
        }

        public void Dispose()
        {
            _isRunning = false;
            _queue.CompleteAdding();
        }
    }
}
