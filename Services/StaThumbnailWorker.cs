using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public sealed class StaThumbnailWorker : IDisposable
    {
        private static readonly Lazy<StaThumbnailWorker> _instance = new(() => new StaThumbnailWorker());
        public static StaThumbnailWorker Instance => _instance.Value;

        private readonly struct ThumbnailRequest
        {
            public string FilePath { get; init; }
            public int Width { get; init; }
            public int Height { get; init; }
        }

        private readonly StaWorkQueue<ThumbnailRequest> _worker;

        private StaThumbnailWorker()
        {
            _worker = new StaWorkQueue<ThumbnailRequest>("FolderPeek_STA_ThumbnailWorker", ExecuteThumbnail);
        }

        public Task<BitmapSource?> GetThumbnailAsync(string filePath, int width = 64, int height = 64, CancellationToken cancellationToken = default)
        {
            return _worker.EnqueueAsync(new ThumbnailRequest
            {
                FilePath = filePath,
                Width = width,
                Height = height
            }, cancellationToken);
        }

        private static BitmapSource? ExecuteThumbnail(ThumbnailRequest req)
        {
            object? shellItemObj = null;
            IntPtr hBitmap = IntPtr.Zero;

            try
            {
                int hr = ShellNative.SHCreateItemFromParsingName(
                    req.FilePath,
                    IntPtr.Zero,
                    ShellNative.IID_IShellItemImageFactory,
                    out shellItemObj);

                if (hr == 0 && shellItemObj is ShellNative.IShellItemImageFactory factory)
                {
                    var size = new ShellNative.SIZE(req.Width, req.Height);
                    // 强制开启 SIIGBF_INCACHEONLY (0x10)，只读本地缓存，严禁触发云端水合下载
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

        public void Dispose()
        {
            _worker.Dispose();
        }
    }
}
