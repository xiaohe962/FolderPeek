using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using FolderPeek.Native;

namespace FolderPeek.Services
{
    public class PeekItemModel
    {
        public string FullPath { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsDirectory { get; set; }
        public bool IsEllipsis { get; set; }
        public ImageSource? Icon { get; set; }
        public long FileSize { get; set; }
        public DateTime LastWriteTime { get; set; }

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

    public class StrCmpLogicalComparer : IComparer<string?>
    {
        public int Compare(string? x, string? y)
        {
            if (x == null && y == null) return 0;
            if (x == null) return -1;
            if (y == null) return 1;
            return Win32.StrCmpLogicalW(x, y);
        }
    }

    public static class FolderScanService
    {
        private static readonly StrCmpLogicalComparer _comparer = new();

        private static bool IsOfflineNetworkPath(string folderPath)
        {
            if (string.IsNullOrWhiteSpace(folderPath)) return true;

            try
            {
                // 1. 映射网络驱动器检测（如 Z:\Folder）
                string? root = Path.GetPathRoot(folderPath);
                if (!string.IsNullOrEmpty(root) &&
                    root.Length >= 2 &&
                    root[1] == ':' &&
                    Win32.GetDriveTypeW(root) == Win32.DRIVE_REMOTE)
                {
                    string localDrive = root.TrimEnd('\\');
                    var remoteSb = new StringBuilder(512);
                    int len = remoteSb.Capacity;
                    int status = Win32.WNetGetConnectionW(localDrive, remoteSb, ref len);
                    if (status != Win32.NO_ERROR && status != Win32.ERROR_MORE_DATA)
                    {
                        // 如 ERROR_CONNECTION_UNAVAIL (1201)、ERROR_NOT_CONNECTED (2250) 等直接熔断
                        return true;
                    }
                    return false;
                }

                // 2. UNC 网络路径检测（区分本地 \\?\C:\ 长路径与真正的 \\Server\Share 或 \\?\UNC\Server\Share）
                string? uncTarget = null;
                if (folderPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    uncTarget = folderPath.Substring(8);
                }
                else if (folderPath.StartsWith(@"\\", StringComparison.Ordinal) &&
                         !folderPath.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                         !folderPath.StartsWith(@"\\.\", StringComparison.Ordinal))
                {
                    uncTarget = folderPath.Substring(2);
                }

                if (!string.IsNullOrEmpty(uncTarget))
                {
                    int slashIdx = uncTarget.IndexOf('\\');
                    string host = slashIdx > 0 ? uncTarget.Substring(0, slashIdx) : uncTarget;
                    if (!string.IsNullOrWhiteSpace(host) &&
                        !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) &&
                        host != "127.0.0.1")
                    {
                        using var tcp = new TcpClient();
                        var connectTask = tcp.ConnectAsync(host, 445);
                        if (!connectTask.Wait(350) || !tcp.Connected)
                        {
                            return true; // SMB 端口快速探测不可达，熔断防线程池阻塞 15~30 秒
                        }
                    }
                }
            }
            catch
            {
                return true;
            }

            return false;
        }

        private static bool IsValidAndVisible(FileSystemInfo fsi, out bool isDir)
        {
            isDir = false;
            try
            {
                string name = fsi.Name;
                if (string.Equals(name, "desktop.ini", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(name, "thumbs.db", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                // 直接读取 WIN32_FIND_DATA 已缓存的 Attributes，零额外 syscall 且不触发云端占位符水合
                var attr = fsi.Attributes;
                if ((attr & FileAttributes.Hidden) != 0)
                {
                    return false;
                }

                isDir = (attr & FileAttributes.Directory) != 0;
                if (!isDir && (attr & FileAttributes.System) != 0)
                {
                    return false;
                }

                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<List<PeekItemModel>> ScanPreviewItemsAsync(string folderPath, bool loadAll = false)
        {
            return await Task.Run(async () =>
            {
                var result = new List<PeekItemModel>();
                try
                {
                    // 前置离线网络驱动器 / UNC 熔断，必须在 Directory.Exists 前执行
                    if (IsOfflineNetworkPath(folderPath)) return result;
                    if (!Directory.Exists(folderPath)) return result;

                    int takeLimit = loadAll ? 2000 : 500;

                    var dirs = new List<DirectoryInfo>();
                    var files = new List<FileInfo>();

                    // 单次 WIN32_FIND_DATA 元数据枚举，避免额外文件属性查询及云端下载
                    var rootDir = new DirectoryInfo(folderPath);
                    foreach (var fsi in rootDir.EnumerateFileSystemInfos())
                    {
                        if (!IsValidAndVisible(fsi, out bool isDir)) continue;

                        if (isDir)
                        {
                            if (dirs.Count < takeLimit && fsi is DirectoryInfo di)
                            {
                                dirs.Add(di);
                            }
                        }
                        else
                        {
                            if (files.Count < takeLimit && fsi is FileInfo fi)
                            {
                                files.Add(fi);
                            }
                        }

                        if (dirs.Count >= takeLimit && files.Count >= takeLimit)
                        {
                            break;
                        }
                    }

                    // 1. 分别执行 StrCmpLogicalW 自然语言排序
                    var sortedDirs = dirs.OrderBy(d => d.Name, _comparer).ToList();
                    var sortedFiles = files.OrderBy(f => f.Name, _comparer).ToList();

                    // 2. 严格按目录在前、文件在后合并
                    var combined = sortedDirs.Select(d => (Entry: (FileSystemInfo)d, IsDir: true))
                        .Concat(sortedFiles.Select(f => (Entry: (FileSystemInfo)f, IsDir: false)))
                        .ToList();

                    bool hasMore = !loadAll && combined.Count > 8;
                    var targetEntries = loadAll ? combined : combined.Take(hasMore ? 8 : combined.Count).ToList();

                    // 3. 构建模型并加载图标
                    foreach (var item in targetEntries)
                    {
                        var model = CreateItemModel(item.Entry, item.IsDir);
                        model.Icon = await SafeIconService.GetFileIconAsync(item.Entry.FullName, item.IsDir);
                        result.Add(model);
                    }

                    // 4. 若总数大于 8 项，且处于宫格模式，动态追加第 9 项省略号
                    if (hasMore)
                    {
                        result.Add(new PeekItemModel
                        {
                            FullPath = folderPath,
                            DisplayName = "...",
                            IsDirectory = false,
                            IsEllipsis = true
                        });
                    }
                }
                catch
                {
                    // 异常防御
                }

                return result;
            });
        }

        private static PeekItemModel CreateItemModel(FileSystemInfo fsi, bool isDir)
        {
            long size = 0;
            DateTime lastWrite = DateTime.MinValue;

            try
            {
                lastWrite = fsi.LastWriteTime;
                if (!isDir && fsi is FileInfo fi)
                {
                    size = fi.Length;
                }
            }
            catch { }

            return new PeekItemModel
            {
                FullPath = fsi.FullName,
                DisplayName = string.IsNullOrEmpty(fsi.Name) ? fsi.FullName : fsi.Name,
                IsDirectory = isDir,
                IsEllipsis = false,
                FileSize = size,
                LastWriteTime = lastWrite
            };
        }
    }
}
