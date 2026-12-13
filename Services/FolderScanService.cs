using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FolderPeek.Models;
using FolderPeek.Native;

namespace FolderPeek.Services
{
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

        public static bool IsOfflineNetworkPath(string folderPath, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(folderPath) || cancellationToken.IsCancellationRequested) return true;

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
                        return true;
                    }
                    return false;
                }

                // 2. UNC 网络路径检测（区分本地 \\?\C:\ 长路径与 UNC）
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
                    if (string.IsNullOrWhiteSpace(host)) return true;

                    // 放行 WSL2 (Hyper-V Socket)、WebDAV (@SSL / @端口) 与本机环回
                    if (string.Equals(host, "wsl.localhost", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(host, "wsl$", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                        host == "127.0.0.1" ||
                        host.Contains('@'))
                    {
                        return false;
                    }

                    // 标准 SMB 主机名受严格 350ms 总超时及外部取消令牌控制，确保超时在 finally 释放 TcpClient 并观察异常
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeoutCts.CancelAfter(350);

                    var tcp = new TcpClient();
                    Task? connectTask = null;
                    try
                    {
                        connectTask = tcp.ConnectAsync(host, 445, timeoutCts.Token).AsTask();
                        _ = connectTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

                        var delayTask = Task.Delay(350, timeoutCts.Token);
                        var completed = Task.WhenAny(connectTask, delayTask).GetAwaiter().GetResult();

                        if (completed != connectTask || connectTask.IsFaulted || connectTask.IsCanceled || !tcp.Connected)
                        {
                            return true;
                        }
                    }
                    finally
                    {
                        tcp.Dispose();
                        if (connectTask != null && connectTask.IsFaulted)
                        {
                            _ = connectTask.Exception;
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

        public static async Task<List<PeekItemModel>> ScanPreviewItemsAsync(
            string folderPath,
            bool loadAll = false,
            CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested) return new List<PeekItemModel>();

            return await Task.Run(async () =>
            {
                var result = new List<PeekItemModel>();
                try
                {
                    if (cancellationToken.IsCancellationRequested) return result;
                    if (IsOfflineNetworkPath(folderPath, cancellationToken)) return result;
                    if (cancellationToken.IsCancellationRequested) return result;
                    if (!Directory.Exists(folderPath)) return result;

                    int takeLimit = loadAll ? 2000 : 500;

                    var dirs = new List<DirectoryInfo>();
                    var files = new List<FileInfo>();

                    var rootDir = new DirectoryInfo(folderPath);
                    try
                    {
                        foreach (var fsi in rootDir.EnumerateFileSystemInfos())
                        {
                            if (cancellationToken.IsCancellationRequested) return result;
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
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                    catch (IOException)
                    {
                    }

                    if (cancellationToken.IsCancellationRequested) return result;

                    var sortedDirs = dirs.OrderBy(d => d.Name, _comparer).ToList();
                    var sortedFiles = files.OrderBy(f => f.Name, _comparer).ToList();

                    var combined = sortedDirs.Select(d => (Entry: (FileSystemInfo)d, IsDir: true))
                        .Concat(sortedFiles.Select(f => (Entry: (FileSystemInfo)f, IsDir: false)))
                        .ToList();

                    bool hasMore = !loadAll && combined.Count > 8;
                    var targetEntries = loadAll ? combined : combined.Take(hasMore ? 8 : combined.Count).ToList();

                    foreach (var item in targetEntries)
                    {
                        if (cancellationToken.IsCancellationRequested) return result;

                        var model = CreateItemModel(item.Entry, item.IsDir, cancellationToken);

                        // 宫格模式下同步预加载最多 8 个图标保障零闪烁首帧呈现；
                        // 瀑布流全量模式留给虚拟化可视区按需异步加载，防止 2000 项卡顿
                        if (!loadAll)
                        {
                            model.Icon = await SafeIconService.GetFileIconAsync(
                                item.Entry.FullName,
                                item.IsDir,
                                model.IsCloudPlaceholder,
                                cancellationToken);
                            if (cancellationToken.IsCancellationRequested) return result;
                        }

                        result.Add(model);
                    }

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
                catch (Exception ex) when (ex is OperationCanceledException || ex is UnauthorizedAccessException || ex is IOException)
                {
                }
                catch
                {
                }

                return result;
            });
        }

        private static PeekItemModel CreateItemModel(FileSystemInfo fsi, bool isDir, CancellationToken cancellationToken)
        {
            long size = 0;
            DateTime lastWrite = DateTime.MinValue;
            bool isCloudPlaceholder = false;

            try
            {
                lastWrite = fsi.LastWriteTime;
                isCloudPlaceholder = (((int)fsi.Attributes) & (Win32.FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS | Win32.FILE_ATTRIBUTE_RECALL_ON_OPEN)) != 0;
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
                IsCloudPlaceholder = isCloudPlaceholder,
                FileSize = size,
                LastWriteTime = lastWrite,
                LoadToken = cancellationToken
            };
        }
    }
}
