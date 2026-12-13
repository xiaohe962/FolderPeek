using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public static class SafeIconService
    {
        private static readonly ConcurrentDictionary<string, ImageSource> _genericExtCache = new();
        private static readonly ConcurrentDictionary<string, (DateTime Modified, ImageSource Icon)> _specificItemCache = new();

        private static readonly string[] _thumbnailExts = { ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif", ".ico" };

        public static async Task<ImageSource?> GetFileIconAsync(string filePath, bool isDirectory)
        {
            try
            {
                if (isDirectory)
                {
                    return GetFolderIcon(filePath);
                }

                string ext = Path.GetExtension(filePath).ToLowerInvariant();

                // 1. 若为常见图片格式，尝试提取本地缩略图
                if (Array.IndexOf(_thumbnailExts, ext) >= 0)
                {
                    var thumbnail = await StaThumbnailWorker.Instance.GetThumbnailAsync(filePath, 64, 64);
                    if (thumbnail != null)
                    {
                        return thumbnail;
                    }
                }

                // 2. 独立项（.exe, .lnk）或普通项区分缓存
                bool isSpecial = ext == ".exe" || ext == ".lnk";
                if (!isSpecial && _genericExtCache.TryGetValue(ext, out var cachedExtIcon))
                {
                    return cachedExtIcon;
                }

                if (isSpecial)
                {
                    DateTime lastWrite = File.GetLastWriteTimeUtc(filePath);
                    if (_specificItemCache.TryGetValue(filePath, out var item) && item.Modified == lastWrite)
                    {
                        return item.Icon;
                    }
                }

                // 3. 调用 SHGetFileInfo 提取系统级图标
                var icon = ExtractIconWithSafeDestroy(filePath);
                if (icon != null)
                {
                    if (!isSpecial)
                    {
                        _genericExtCache.TryAdd(ext, icon);
                    }
                    else
                    {
                        _specificItemCache[filePath] = (File.GetLastWriteTimeUtc(filePath), icon);
                    }
                }
                return icon;
            }
            catch
            {
                return null;
            }
        }

        private static ImageSource? GetFolderIcon(string folderPath)
        {
            bool hasCustomSettings = false;
            long desktopIniTicks = 0;
            DateTime timeStamp = DateTime.MinValue;

            try
            {
                string iniPath = Path.Combine(folderPath, "desktop.ini");
                if (File.Exists(iniPath))
                {
                    hasCustomSettings = true;
                    timeStamp = File.GetLastWriteTimeUtc(iniPath);
                    desktopIniTicks = timeStamp.Ticks;
                }
                else
                {
                    var attr = File.GetAttributes(folderPath);
                    if ((attr & (FileAttributes.ReadOnly | FileAttributes.System)) != 0)
                    {
                        hasCustomSettings = true;
                        timeStamp = Directory.GetLastWriteTimeUtc(folderPath);
                    }
                }
            }
            catch
            {
            }

            // A. 自定义图标文件夹：将 desktop.ini LastWriteTimeUtc.Ticks 纳入缓存键与版本校验，防止原地换图标不更新目录时间导致缓存失效滞后
            if (hasCustomSettings)
            {
                string cacheKey = $"folder:{folderPath.ToLowerInvariant()}|{desktopIniTicks}";
                if (_specificItemCache.TryGetValue(cacheKey, out var cachedCustom) && cachedCustom.Modified == timeStamp)
                {
                    return cachedCustom.Icon;
                }

                // 优先通过 Shell 针对文件夹物理路径提取自定义图标
                var customIcon = ExtractIconWithSafeDestroy(folderPath);

                // 若系统提取失败，解析 desktop.ini 作为第二重兜底保障
                if (customIcon == null)
                {
                    customIcon = TryParseDesktopIniIcon(folderPath);
                }

                if (customIcon != null)
                {
                    _specificItemCache[cacheKey] = (timeStamp, customIcon);
                    return customIcon;
                }
            }

            // B. 普通标准文件夹：使用全局单例 __folder__ 缓存
            if (_genericExtCache.TryGetValue("__folder__", out var cachedFolder))
            {
                return cachedFolder;
            }

            var defaultFolderIcon = ExtractIconWithSafeDestroy(folderPath);
            if (defaultFolderIcon != null)
            {
                _genericExtCache.TryAdd("__folder__", defaultFolderIcon);
            }
            return defaultFolderIcon;
        }

        private static ImageSource? TryParseDesktopIniIcon(string folderPath)
        {
            try
            {
                string iniPath = Path.Combine(folderPath, "desktop.ini");
                if (!File.Exists(iniPath)) return null;

                string[] lines = File.ReadAllLines(iniPath);
                string? iconPath = null;
                int iconIndex = 0;

                foreach (var line in lines)
                {
                    string trimmed = line.Trim();
                    if (trimmed.StartsWith("IconResource=", StringComparison.OrdinalIgnoreCase))
                    {
                        string val = trimmed.Substring("IconResource=".Length).Trim();
                        int commaIdx = val.LastIndexOf(',');
                        if (commaIdx >= 0)
                        {
                            iconPath = val.Substring(0, commaIdx).Trim().Trim('"');
                            int.TryParse(val.Substring(commaIdx + 1).Trim(), out iconIndex);
                        }
                        else
                        {
                            iconPath = val.Trim('"');
                        }
                        break;
                    }
                    else if (trimmed.StartsWith("IconFile=", StringComparison.OrdinalIgnoreCase))
                    {
                        iconPath = trimmed.Substring("IconFile=".Length).Trim().Trim('"');
                    }
                    else if (trimmed.StartsWith("IconIndex=", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(trimmed.Substring("IconIndex=".Length).Trim(), out iconIndex);
                    }
                }

                if (!string.IsNullOrEmpty(iconPath))
                {
                    iconPath = Environment.ExpandEnvironmentVariables(iconPath);
                    if (!Path.IsPathRooted(iconPath))
                    {
                        iconPath = Path.Combine(folderPath, iconPath);
                    }

                    if (File.Exists(iconPath))
                    {
                        return ExtractIconFromFile(iconPath, iconIndex);
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static ImageSource? ExtractIconFromFile(string filePath, int iconIndex)
        {
            try
            {
                string ext = Path.GetExtension(filePath).ToLowerInvariant();
                if (ext == ".ico" && iconIndex == 0)
                {
                    return ExtractIconWithSafeDestroy(filePath);
                }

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
                finally
                {
                    if (hIconLarge != IntPtr.Zero) Win32.DestroyIcon(hIconLarge);
                    if (hIconSmall != IntPtr.Zero) Win32.DestroyIcon(hIconSmall);
                }

                return ExtractIconWithSafeDestroy(filePath);
            }
            catch
            {
                return null;
            }
        }

        private static ImageSource? ExtractIconWithSafeDestroy(string path)
        {
            var shinfo = new ShellNative.SHFILEINFO();
            uint flags = ShellNative.SHGFI_ICON | ShellNative.SHGFI_LARGEICON;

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

            try
            {
                var bs = Imaging.CreateBitmapSourceFromHIcon(
                    shinfo.hIcon,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze(); // 确保跨线程与低 GC
                return bs;
            }
            finally
            {
                // 100% 显式回收 User32 HICON
                Win32.DestroyIcon(shinfo.hIcon);
            }
        }
    }
}
