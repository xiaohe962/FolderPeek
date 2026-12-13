using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public static class SafeIconService
    {
        private const int MaxCacheEntries = 512;

        private static readonly ConcurrentDictionary<string, ImageSource> _genericExtCache = new();
        private static readonly ConcurrentDictionary<string, (DateTime Modified, ImageSource Icon)> _specificItemCache = new();

        private static readonly string[] _thumbnailExts = { ".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif", ".ico" };

        private static bool IsCloudPlaceholderAttr(FileAttributes attr)
        {
            return (((int)attr) & (Win32.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | Win32.FILE_ATTRIBUTE_RECALL_ON_OPEN)) != 0;
        }

        public static async Task<ImageSource?> GetFileIconAsync(
            string filePath,
            bool isDirectory,
            bool isCloudPlaceholder = false,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return null;

            try
            {
                if (isDirectory)
                {
                    return await GetFolderIconAsync(filePath, isCloudPlaceholder, cancellationToken);
                }

                string ext = Path.GetExtension(filePath).ToLowerInvariant();

                // 0. 云端占位文件（OneDrive 仅联机）：严禁访问物理实体或提取缩略图，强制使用 SHGFI_USEFILEATTRIBUTES
                if (isCloudPlaceholder)
                {
                    string cacheKey = string.IsNullOrEmpty(ext) ? "__generic_file__" : ext;
                    if (_genericExtCache.TryGetValue(cacheKey, out var cachedPlaceholderIcon))
                    {
                        return cachedPlaceholderIcon;
                    }

                    string queryName = string.IsNullOrEmpty(ext) ? Path.GetFileName(filePath) : ("placeholder" + ext);
                    var attrIcon = await StaIconWorker.Instance.GetPlaceholderIconByAttributesAsync(queryName, false, cancellationToken);
                    if (attrIcon != null)
                    {
                        SetBoundedGenericCache(cacheKey, attrIcon);
                    }
                    return attrIcon;
                }

                // 1. 图片缩略图路由至独立 StaThumbnailWorker
                if (Array.IndexOf(_thumbnailExts, ext) >= 0)
                {
                    var thumbnail = await StaThumbnailWorker.Instance.GetThumbnailAsync(filePath, 64, 64, cancellationToken);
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

                // 3. 常规基础图标统一路由至轻快独立 StaIconWorker
                var icon = await StaIconWorker.Instance.GetShellIconAsync(filePath, cancellationToken);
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

        private static async Task<ImageSource?> GetFolderIconAsync(
            string folderPath,
            bool isCloudPlaceholder,
            CancellationToken cancellationToken)
        {
            if (isCloudPlaceholder)
            {
                if (_genericExtCache.TryGetValue("__folder__", out var cachedFolderPlaceholder))
                {
                    return cachedFolderPlaceholder;
                }

                var attrFolderIcon = await StaIconWorker.Instance.GetPlaceholderIconByAttributesAsync("folder", true, cancellationToken);
                if (attrFolderIcon != null)
                {
                    SetBoundedGenericCache("__folder__", attrFolderIcon);
                }
                return attrFolderIcon;
            }

            bool hasCustomSettings = false;
            long desktopIniTicks = 0;
            DateTime timeStamp = DateTime.MinValue;

            try
            {
                string iniPath = Path.Combine(folderPath, "desktop.ini");
                var iniInfo = new FileInfo(iniPath);
                if (iniInfo.Exists)
                {
                    // 若 desktop.ini 本身是仅联机云端占位符，跳过读取避免触发静默下载
                    if (!IsCloudPlaceholderAttr(iniInfo.Attributes))
                    {
                        hasCustomSettings = true;
                        timeStamp = iniInfo.LastWriteTimeUtc;
                        desktopIniTicks = timeStamp.Ticks;
                    }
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

                ImageSource? customIcon = await StaIconWorker.Instance.GetShellIconAsync(folderPath, cancellationToken);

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

            var defaultFolderIcon = await StaIconWorker.Instance.GetShellIconAsync(folderPath, cancellationToken);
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
                var iniInfo = new FileInfo(iniPath);
                if (!iniInfo.Exists || IsCloudPlaceholderAttr(iniInfo.Attributes)) return null;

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

                    var iconFileInfo = new FileInfo(iconPath);
                    if (iconFileInfo.Exists && !IsCloudPlaceholderAttr(iconFileInfo.Attributes))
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
                    return await StaIconWorker.Instance.GetShellIconAsync(filePath, cancellationToken);
                }

                var extracted = await StaIconWorker.Instance.ExtractIconExAsync(filePath, iconIndex, cancellationToken);
                if (extracted != null || cancellationToken.IsCancellationRequested)
                {
                    return extracted;
                }

                return await StaIconWorker.Instance.GetShellIconAsync(filePath, cancellationToken);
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
