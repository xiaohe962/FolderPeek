using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
    }

    public static class ShellItemResolver
    {
        // 静态缓存已知桌面物理路径，消除每次悬停重复调用的 COM 开销
        private static readonly string? _userDesktop = ShellNative.GetKnownFolderPath(ShellNative.FOLDERID_Desktop);
        private static readonly string? _publicDesktop = ShellNative.GetKnownFolderPath(ShellNative.FOLDERID_PublicDesktop);

        // 按需懒加载缓存：[iniPath] -> (LastWriteUtc, LocalizedName -> PhysicalFileName)
        private static readonly ConcurrentDictionary<string, (DateTime LastWriteUtc, Dictionary<string, string> Map)> _localizedIniCache = new();

        private static readonly CacheRequest _listItemCacheRequest = CreateCacheRequest();

        private static CacheRequest CreateCacheRequest()
        {
            var cr = new CacheRequest();
            cr.Add(AutomationElement.ControlTypeProperty);
            cr.Add(AutomationElement.NameProperty);
            cr.Add(AutomationElement.BoundingRectangleProperty);
            cr.TreeScope = TreeScope.Element;
            return cr;
        }

        public static DesktopTargetInfo? ResolveAtPoint(Point physicalPt)
        {
            try
            {
                // 1. 廉价 Win32 句柄前置拦截：在发起跨进程 UIA RPC 前，直接淘汰所有非桌面窗口
                var pt = new Win32.POINT { X = (int)Math.Round(physicalPt.X), Y = (int)Math.Round(physicalPt.Y) };
                IntPtr hitHwnd = Win32.WindowFromPoint(pt);
                if (hitHwnd == IntPtr.Zero) return null;

                IntPtr hitRoot = Win32.GetAncestor(hitHwnd, Win32.GA_ROOT);
                if (hitRoot == IntPtr.Zero) return null;

                var rootSb = new StringBuilder(256);
                Win32.GetClassName(hitRoot, rootSb, 256);
                string hitRootClass = rootSb.ToString();
                if (hitRootClass != "Progman" && hitRootClass != "WorkerW")
                {
                    return null;
                }

                // 2. 启用 CacheRequest 批量预取属性并沿 UIA 树回溯至 ListItem
                string rawName;
                Rect itemRect;

                using (_listItemCacheRequest.Activate())
                {
                    var element = AutomationElement.FromPoint(physicalPt);
                    if (element == null) return null;

                    var walker = TreeWalker.ControlViewWalker;
                    while (element != null && element.Cached.ControlType != ControlType.ListItem)
                    {
                        element = walker.GetParent(element, _listItemCacheRequest);
                    }

                    if (element == null) return null;

                    rawName = element.Cached.Name;
                    itemRect = element.Cached.BoundingRectangle;
                }

                if (string.IsNullOrWhiteSpace(rawName) || string.IsNullOrEmpty(_userDesktop)) return null;

                // 3. 常规四段式极速探测链
                string[] candidates =
                {
                    Path.Combine(_userDesktop, rawName),
                    Path.Combine(_userDesktop, rawName + ".lnk"),
                    string.IsNullOrEmpty(_publicDesktop) ? string.Empty : Path.Combine(_publicDesktop, rawName),
                    string.IsNullOrEmpty(_publicDesktop) ? string.Empty : Path.Combine(_publicDesktop, rawName + ".lnk")
                };

                foreach (var candidate in candidates)
                {
                    var targetInfo = TryBuildTargetInfo(candidate, rawName, itemRect);
                    if (targetInfo != null) return targetInfo;
                }

                // 4. 按需懒加载 desktop.ini [LocalizedFileNames] 映射（仅常规探测未命中时触发）
                return TryResolveLocalizedDesktopItem(rawName, itemRect);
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

        private static DesktopTargetInfo? TryResolveLocalizedDesktopItem(string rawName, Rect itemRect)
        {
            string?[] desktopDirs = { _userDesktop, _publicDesktop };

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
