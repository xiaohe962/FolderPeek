using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public class DesktopTargetInfo
    {
        public string FolderPath { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;
        public Rect PhysicalBoundingRect { get; set; }
        public CancellationToken CancellationToken { get; set; } = CancellationToken.None;
    }

    public static class ShellItemResolver
    {
        private const long DesktopPathTtlMs = 10_000;
        private static readonly object _desktopPathLock = new();
        private static long _lastDesktopPathTick = -DesktopPathTtlMs;
        private static volatile string? _userDesktop;
        private static volatile string? _publicDesktop;

        // 按需懒加载缓存：[iniPath] -> (LastWriteUtc, LocalizedName -> PhysicalFileName)
        private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, Dictionary<string, string> Map)> _localizedIniCache = new();

        public static void InvalidateDesktopPathCache()
        {
            Interlocked.Exchange(ref _lastDesktopPathTick, -DesktopPathTtlMs);
        }

        private static (string? UserDesktop, string? PublicDesktop) GetDesktopPaths()
        {
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref _lastDesktopPathTick);

            if (now - last >= DesktopPathTtlMs || string.IsNullOrEmpty(_userDesktop))
            {
                lock (_desktopPathLock)
                {
                    now = Environment.TickCount64;
                    if (now - _lastDesktopPathTick >= DesktopPathTtlMs || string.IsNullOrEmpty(_userDesktop))
                    {
                        _userDesktop = ShellNative.GetKnownFolderPath(ShellNative.FOLDERID_Desktop);
                        _publicDesktop = ShellNative.GetKnownFolderPath(ShellNative.FOLDERID_PublicDesktop);
                        Interlocked.Exchange(ref _lastDesktopPathTick, now);
                    }
                }
            }

            return (_userDesktop, _publicDesktop);
        }

        private static bool IsAllowedDesktopOrTooltipClass(string className)
        {
            return className == "Progman" ||
                   className == "WorkerW" ||
                   className == "SysListView32" ||
                   className == "SHELLDLL_DefView" ||
                   className == "tooltips_class32";
        }

        private static string GetWindowClassName(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return string.Empty;
            var sb = new StringBuilder(256);
            int len = Win32.GetClassName(hwnd, sb, sb.Capacity);
            return len > 0 ? sb.ToString() : string.Empty;
        }

        public static DesktopTargetInfo? ResolveAtPoint(Point physicalPt)
        {
            try
            {
                // 1. 兼容透明覆盖层与工具气泡的前置 Win32 过滤
                var pt = new Win32.POINT { X = (int)Math.Round(physicalPt.X), Y = (int)Math.Round(physicalPt.Y) };
                IntPtr hitHwnd = Win32.WindowFromPoint(pt);
                if (hitHwnd == IntPtr.Zero) return null;

                IntPtr hitRoot = Win32.GetAncestor(hitHwnd, Win32.GA_ROOT);
                if (hitRoot == IntPtr.Zero) hitRoot = hitHwnd;

                long leafExStyle = Win32.GetWindowLongPtr(hitHwnd, Win32.GWL_EXSTYLE).ToInt64();
                long rootExStyle = hitRoot != hitHwnd
                    ? Win32.GetWindowLongPtr(hitRoot, Win32.GWL_EXSTYLE).ToInt64()
                    : leafExStyle;

                bool isTransparentOverlay = ((leafExStyle | rootExStyle) & Win32.WS_EX_TRANSPARENT) != 0;

                string leafClass = GetWindowClassName(hitHwnd);
                string rootClass = hitRoot != hitHwnd ? GetWindowClassName(hitRoot) : leafClass;
                bool isAllowedClass = IsAllowedDesktopOrTooltipClass(leafClass) || IsAllowedDesktopOrTooltipClass(rootClass);

                // 仅当既不具备 WS_EX_TRANSPARENT 样式，又不在桌面/系统气泡允许类名列表中时，才提前淘汰
                if (!isTransparentOverlay && !isAllowedClass)
                {
                    return null;
                }

                // 2. 每次局部实例化轻量 CacheRequest（严禁静态共享引发跨线程栈竞争异常）
                var cacheRequest = new CacheRequest();
                cacheRequest.Add(AutomationElement.ControlTypeProperty);
                cacheRequest.Add(AutomationElement.NameProperty);
                cacheRequest.Add(AutomationElement.BoundingRectangleProperty);
                cacheRequest.TreeScope = TreeScope.Element;

                string rawName;
                Rect itemRect;

                using (cacheRequest.Activate())
                {
                    var element = AutomationElement.FromPoint(physicalPt);
                    if (element == null) return null;

                    var walker = TreeWalker.ControlViewWalker;
                    while (element != null && element.Cached.ControlType != ControlType.ListItem)
                    {
                        element = walker.GetParent(element, cacheRequest);
                    }

                    if (element == null) return null;

                    rawName = element.Cached.Name;
                    itemRect = element.Cached.BoundingRectangle;
                }

                var (userDesktop, publicDesktop) = GetDesktopPaths();
                if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrEmpty(userDesktop)) return null;

                // 3. 常规四段式极速探测链
                string[] candidates =
                {
                    Path.Combine(userDesktop, rawName),
                    Path.Combine(userDesktop, rawName + ".lnk"),
                    string.IsNullOrEmpty(publicDesktop) ? string.Empty : Path.Combine(publicDesktop, rawName),
                    string.IsNullOrEmpty(publicDesktop) ? string.Empty : Path.Combine(publicDesktop, rawName + ".lnk")
                };

                foreach (var candidate in candidates)
                {
                    var targetInfo = TryBuildTargetInfo(candidate, rawName, itemRect);
                    if (targetInfo != null) return targetInfo;
                }

                // 4. 按需懒加载 desktop.ini [LocalizedFileNames] 映射
                return TryResolveLocalizedDesktopItem(rawName, itemRect, userDesktop, publicDesktop);
            }
            catch
            {
                return null;
            }
        }

        private static DesktopTargetInfo? TryBuildTargetInfo(string candidate, string displayName, Rect itemRect)
        {
            if (string.IsNullOrEmpty(candidate)) return null;

            if (Directory.Exists(candidate))
            {
                return new DesktopTargetInfo
                {
                    FolderPath = candidate,
                    FolderName = displayName,
                    PhysicalBoundingRect = itemRect
                };
            }

            if (candidate.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(candidate))
            {
                string? target = ShellNative.ResolveShortcutTarget(candidate);
                if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
                {
                    return new DesktopTargetInfo
                    {
                        FolderPath = target,
                        FolderName = displayName,
                        PhysicalBoundingRect = itemRect
                    };
                }
            }

            return null;
        }

        private static DesktopTargetInfo? TryResolveLocalizedDesktopItem(
            string rawName,
            Rect itemRect,
            string? userDesktop,
            string? publicDesktop)
        {
            string?[] desktopDirs = { userDesktop, publicDesktop };

            foreach (var dir in desktopDirs)
            {
                if (string.IsNullOrEmpty(dir)) continue;

                string iniPath = Path.Combine(dir, "desktop.ini");
                if (!File.Exists(iniPath)) continue;

                var map = GetOrLoadLocalizedMap(iniPath);
                if (map.TryGetValue(rawName, out string? physicalFileName) && !string.IsNullOrEmpty(physicalFileName))
                {
                    string physicalPath = Path.Combine(dir, physicalFileName);
                    var resolved = TryBuildTargetInfo(physicalPath, rawName, itemRect)
                                   ?? TryBuildTargetInfo(physicalPath + ".lnk", rawName, itemRect);
                    if (resolved != null) return resolved;
                }
            }

            return null;
        }

        private static Dictionary<string, string> GetOrLoadLocalizedMap(string iniPath)
        {
            try
            {
                DateTime writeTime = File.GetLastWriteTimeUtc(iniPath);
                string key = iniPath.ToLowerInvariant();

                if (_localizedIniCache.TryGetValue(key, out var cached) && cached.LastWriteUtc == writeTime)
                {
                    return cached.Map;
                }

                var newMap = ParseLocalizedFileNames(iniPath);
                _localizedIniCache[key] = (writeTime, newMap);
                return newMap;
            }
            catch
            {
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
        }

        private static Dictionary<string, string> ParseLocalizedFileNames(string iniPath)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder(512);

            char[] buffer = new char[8192];
            uint len = Win32.GetPrivateProfileSectionW("LocalizedFileNames", buffer, (uint)buffer.Length, iniPath);
            if (len == buffer.Length - 2)
            {
                buffer = new char[65536];
                len = Win32.GetPrivateProfileSectionW("LocalizedFileNames", buffer, (uint)buffer.Length, iniPath);
            }

            if (len == 0) return map;

            int start = 0;
            for (int i = 0; i < (int)len; i++)
            {
                if (buffer[i] == '\0')
                {
                    if (i > start)
                    {
                        ParseLocalizedEntry(new string(buffer, start, i - start), map, sb);
                    }
                    start = i + 1;
                }
            }

            if ((int)len > start)
            {
                ParseLocalizedEntry(new string(buffer, start, (int)len - start), map, sb);
            }

            return map;
        }

        private static void ParseLocalizedEntry(string entry, Dictionary<string, string> map, StringBuilder sb)
        {
            string trimmed = entry.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(";") || trimmed.StartsWith("#"))
                return;

            int eqIdx = trimmed.IndexOf('=');
            if (eqIdx <= 0) return;

            string physicalName = trimmed.Substring(0, eqIdx).Trim();
            string rawVal = trimmed.Substring(eqIdx + 1).Trim();
            if (string.IsNullOrEmpty(physicalName) || string.IsNullOrEmpty(rawVal)) return;

            string displayVal = rawVal;
            if (rawVal.StartsWith("@", StringComparison.Ordinal))
            {
                sb.Clear();
                if (ShellNative.SHLoadIndirectString(rawVal, sb, (uint)sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0)
                {
                    displayVal = sb.ToString();
                }
            }

            if (!string.IsNullOrWhiteSpace(displayVal))
            {
                map[displayVal] = physicalName;
            }
        }
    }
}
