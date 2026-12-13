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
    public class StaThumbnailWorker : IDisposable
    {
        private static readonly Lazy<StaThumbnailWorker> _instance = new Lazy<StaThumbnailWorker>(() => new StaThumbnailWorker());
        public static StaThumbnailWorker Instance => _instance.Value;

        private class WorkItem
        {
            public required string FilePath { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
            public required TaskCompletionSource<BitmapSource?> Tcs { get; init; }
        }

        private readonly BlockingCollection<WorkItem> _queue = new BlockingCollection<WorkItem>();
        private readonly Thread _staThread;
        private volatile bool _isRunning = true;

        private StaThumbnailWorker()
        {
            _staThread = new Thread(ProcessQueue)
            {
                IsBackground = true,
                Name = "FolderPeek_STA_ThumbnailWorker"
            };
            _staThread.SetApartmentState(ApartmentState.STA);
            _staThread.Start();
        }

        public Task<BitmapSource?> GetThumbnailAsync(string filePath, int width = 64, int height = 64)
        {
            var tcs = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Add(new WorkItem
            {
                FilePath = filePath,
                Width = width,
                Height = height,
                Tcs = tcs
            });

            // 1.5 秒硬超时熔断
            return Task.WhenAny(tcs.Task, Task.Delay(1500)).ContinueWith(t =>
            {
                if (t.Result == tcs.Task)
                {
                    return tcs.Task.Result;
                }
                return (BitmapSource?)null;
            });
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

                object? shellItemObj = null;
                IntPtr hBitmap = IntPtr.Zero;
                BitmapSource? result = null;

                try
                {
                    int hr = ShellNative.SHCreateItemFromParsingName(
                        item.FilePath,
                        IntPtr.Zero,
                        ShellNative.IID_IShellItemImageFactory,
                        out shellItemObj);

                    if (hr == 0 && shellItemObj is ShellNative.IShellItemImageFactory factory)
                    {
                        var size = new ShellNative.SIZE(item.Width, item.Height);
                        // 强制开启 SIIGBF_INCACHEONLY (0x10)，只使用本地缓存，严禁云端水合下载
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
                            bs.Freeze(); // 跨线程冻结
                            result = bs;
                        }
                    }
                }
                catch
                {
                    result = null;
                }
                finally
                {
                    // 1. 释放 GDI 位图对象
                    if (hBitmap != IntPtr.Zero)
                    {
                        Win32.DeleteObject(hBitmap);
                    }

                    // 2. 显式释放 RCW，防止锁死桌面文件
                    if (shellItemObj != null)
                    {
                        try { Marshal.ReleaseComObject(shellItemObj); } catch { }
                    }
                }

                item.Tcs.TrySetResult(result);
            }
        }

        public void Dispose()
        {
            _isRunning = false;
            _queue.CompleteAdding();
        }
    }
}
