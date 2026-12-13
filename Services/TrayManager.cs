using System;
using System.Drawing;
using System.Windows.Forms;
using Microsoft.Win32;

namespace FolderPeek.Services
{
    public class TrayManager : IDisposable
    {
        private readonly NotifyIcon _notifyIcon;
        private readonly Icon _trayIcon;
        private readonly ToolStripMenuItem _enableItem;
        private readonly ToolStripMenuItem _startupItem;
        private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AppName = "FolderPeek";

        public event Action<bool>? EnabledToggled;
        public event Action? ReloadHooksRequested;

        public TrayManager()
        {
            _trayIcon = LoadEmbeddedTrayIcon();

            _notifyIcon = new NotifyIcon();
            _notifyIcon.Icon = _trayIcon;
            _notifyIcon.Text = "FolderPeek - 桌面文件夹悬浮速览";

            var contextMenu = new ContextMenuStrip();

            var titleItem = new ToolStripMenuItem("FolderPeek 桌面速览") { Enabled = false };
            if (titleItem.Font != null)
            {
                titleItem.Font = new Font(titleItem.Font, FontStyle.Bold);
            }
            contextMenu.Items.Add(titleItem);
            contextMenu.Items.Add(new ToolStripSeparator());

            _enableItem = new ToolStripMenuItem("启用悬停预览");
            _enableItem.Checked = true;
            _enableItem.Click += (s, e) =>
            {
                _enableItem.Checked = !_enableItem.Checked;
                EnabledToggled?.Invoke(_enableItem.Checked);
            };
            contextMenu.Items.Add(_enableItem);

            var reloadHooksItem = new ToolStripMenuItem("重载悬停钩子", null, (s, e) =>
            {
                ReloadHooksRequested?.Invoke();
            });
            contextMenu.Items.Add(reloadHooksItem);

            _startupItem = new ToolStripMenuItem("开机自启动");
            _startupItem.Checked = IsRunAtStartupEnabled();
            _startupItem.Click += (s, e) =>
            {
                ToggleRunAtStartup(!_startupItem.Checked);
            };
            contextMenu.Items.Add(_startupItem);

            contextMenu.Items.Add(new ToolStripSeparator());

            var exitItem = new ToolStripMenuItem("退出", null, (s, e) =>
            {
                System.Windows.Application.Current.Shutdown();
            });
            contextMenu.Items.Add(exitItem);

            _notifyIcon.ContextMenuStrip = contextMenu;
            _notifyIcon.Visible = true;
        }

        private static Icon LoadEmbeddedTrayIcon()
        {
            try
            {
                var asm = typeof(TrayManager).Assembly;
                using var stream = asm.GetManifestResourceStream("FolderPeek.Resources.app.ico");
                if (stream != null)
                {
                    return new Icon(stream);
                }
            }
            catch { }
            return (Icon)SystemIcons.Application.Clone();
        }

        private bool IsRunAtStartupEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, false);
                return key?.GetValue(AppName) != null;
            }
            catch
            {
                return false;
            }
        }

        private void ToggleRunAtStartup(bool enable)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, true);
                if (key != null)
                {
                    if (enable)
                    {
                        string? exePath = Environment.ProcessPath;
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            key.SetValue(AppName, $"\"{exePath}\"");
                            _startupItem.Checked = true;
                        }
                    }
                    else
                    {
                        key.DeleteValue(AppName, false);
                        _startupItem.Checked = false;
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"设置开机自启动失败: {ex.Message}", "FolderPeek", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public void Dispose()
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _trayIcon.Dispose();
        }
    }
}
