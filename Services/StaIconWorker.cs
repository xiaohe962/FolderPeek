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
    public sealed class StaIconWorker : IDisposable
    {
        private static readonly Lazy<StaIconWorker> _instance = new(() => new StaIconWorker());
        public static StaIconWorker Instance => _instance.Value;

        private readonly struct IconRequest
        {
            public bool UseExtractIconEx { get; init; }
            public string FilePath { get; init; }
            public int IconIndex { get; init; }
        }

        private readonly StaWorkQueue<IconRequest> _worker;

        private StaIconWorker()
        {
            _worker = new StaWorkQueue<IconRequest>("FolderPeek_STA_IconWorker", ExecuteIconWork);
        }

        public Task<BitmapSource?> GetShellIconAsync(string path, CancellationToken cancellationToken = default)
        {
            return _worker.EnqueueAsync(new IconRequest
            {
                UseExtractIconEx = false,
                FilePath = path,
                IconIndex = 0
            }, cancellationToken);
        }

        public Task<BitmapSource?> ExtractIconExAsync(string filePath, int iconIndex, CancellationToken cancellationToken = default)
        {
            return _worker.EnqueueAsync(new IconRequest
            {
                UseExtractIconEx = true,
                FilePath = filePath,
                IconIndex = iconIndex
            }, cancellationToken);
        }

        private static BitmapSource? ExecuteIconWork(IconRequest req)
        {
            if (req.UseExtractIconEx)
            {
                return ExecuteExtractIconEx(req.FilePath, req.IconIndex);
            }
            return ExecuteShellIcon(req.FilePath);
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
            _worker.Dispose();
        }
    }
}
