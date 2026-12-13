using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;

namespace FolderPeek.Services
{
    public static class SafeIconService
    {
        private const int MaxCacheEntries = 512;

        private static readonly ConcurrentDictionary<string, ImageSource> _genericExtCache = new();
        private static readonly ConcurrentDictionary<string, (DateTime Modified, ImageSource Icon)> _specificItemCache = new();

        private static readonly string[] _thumbnailExts = { ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif", ".ico" };

        public static async Task<ImageSource?> GetFileIconAsync(string filePath, bool isDirectory, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return null;

            try
            {
                if (isDirectory)
                {
                    return await GetFolderIconAsync(filePath, cancellationToken);
                }

                string ext = Path.GetExtension(filePath).ToLowerInvariant();

                // 1. 若为常见图片格式，优先通过 STA 线程提取本地缓存缩略图
                if (Array.IndexOf(_thumbnailExts, ext) >= 0)
                {
                    var thumbnail = await StaShellWorker.Instance.GetThumbnailAsync(filePath, 64, 64, cancellationToken);
                    if (thumbnail != null || cancellationToken.IsCancellationRequested)
                    {
                        return thumbnail;
                    }
                }

                // 2. 独立项（.exe, .lnk）与普通扩展名分别查缓存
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

                // 3. 统一调度至专用 STA 线程执行 SHGetFileInfo，防止 MTA 触发第三方 Shell 扩展崩溃或死锁
                var icon = await StaShellWorker.Instance.GetShellIconAsync(filePath, cancellationToken);
                if (icon != null)
                {
                    if (!isSpecial)
                    {
                        SetBoundedGenericCache(ext, icon);
                    }
                    else
                    {
                        SetBoundedSpecificCache(filePath, File.GetLastWriteTimeUtc(filePath), icon);
                    }
                }
                return icon;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<ImageSource?> GetFolderIconAsync(string folderPath, CancellationToken cancellationToken)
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

            // A. 自定义图标文件夹：将 desktop.ini LastWriteTimeUtc.Ticks 纳入缓存键与版本校验
            if (hasCustomSettings)
            {
                string cacheKey = $"folder:{folderPath.ToLowerInvariant()}|{desktopIniTicks}";
                if (_specificItemCache.TryGetValue(cacheKey, out var cachedCustom) && cachedCustom.Modified == timeStamp)
                {
                    return cachedCustom.Icon;
                }

                ImageSource? customIcon = await StaShellWorker.Instance.GetShellIconAsync(folderPath, cancellationToken);

                if (customIcon == null && !cancellationToken.IsCancellationRequested)
                {
                    customIcon = await TryParseDesktopIniIconAsync(folderPath, cancellationToken);
                }

                if (customIcon != null)
                {
                    SetBoundedSpecificCache(cacheKey, timeStamp, customIcon);
                    return customIcon;
                }
            }

            // B. 普通标准文件夹：使用全局单例 __folder__ 缓存
            if (_genericExtCache.TryGetValue("__folder__", out var cachedFolder))
            {
                return cachedFolder;
            }

            var defaultFolderIcon = await StaShellWorker.Instance.GetShellIconAsync(folderPath, cancellationToken);
            if (defaultFolderIcon != null)
            {
                SetBoundedGenericCache("__folder__", defaultFolderIcon);
            }
            return defaultFolderIcon;
        }

        private static async Task<ImageSource?> TryParseDesktopIniIconAsync(string folderPath, CancellationToken cancellationToken)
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
                        return await ExtractIconFromFileAsync(iconPath, iconIndex, cancellationToken);
                    }
                }
            }
            catch
            {
            }

            return null;
        }

        private static async Task<ImageSource?> ExtractIconFromFileAsync(string filePath, int iconIndex, CancellationToken cancellationToken)
        {
            try
            {
                string ext = Path.GetExtension(filePath).ToLowerInvariant();
                if (ext == ".ico" && iconIndex == 0)
                {
                    return await StaShellWorker.Instance.GetShellIconAsync(filePath, cancellationToken);
                }

                var extracted = await StaShellWorker.Instance.ExtractIconExAsync(filePath, iconIndex, cancellationToken);
                if (extracted != null || cancellationToken.IsCancellationRequested)
                {
                    return extracted;
                }

                return await StaShellWorker.Instance.GetShellIconAsync(filePath, cancellationToken);
            }
            catch
            {
                return null;
            }
        }

        private static void SetBoundedGenericCache(string key, ImageSource icon)
        {
            if (_genericExtCache.Count >= MaxCacheEntries && !_genericExtCache.ContainsKey(key))
            {
                _genericExtCache.Clear();
            }
            _genericExtCache.TryAdd(key, icon);
        }

        private static void SetBoundedSpecificCache(string key, DateTime modified, ImageSource icon)
        {
            if (_specificItemCache.Count >= MaxCacheEntries && !_specificItemCache.ContainsKey(key))
            {
                _specificItemCache.Clear();
            }
            _specificItemCache[key] = (modified, icon);
        }
    }
}
