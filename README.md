# FolderPeek

**FolderPeek** 是一款面向 Windows 10 / Windows 11 的轻量级桌面文件夹悬浮速览工具。当鼠标悬停于桌面文件夹图标（支持普通目录、指向特殊系统文件夹的 `PIDL .lnk` 快捷方式、本地化桌面目录及 WSL2/WebDAV 快捷方式）时，软件在不抢占当前活动窗口焦点的前提下，即时弹出自适应悬浮卡片展示目录内容，支持宫格速览、瀑布流全量滚动浏览以及双击防穿透安全启动。

## 核心特性

- **无焦点悬浮与零白闪体验**
  - 三重无焦点防护（`ShowActivated=False`、`WS_EX_NOACTIVATE`、`WM_MOUSEACTIVATE -> MA_NOACTIVATE`），不打断当前输入焦点。
  - 四道零白闪防线（`NULL_BRUSH` 类画刷、拦截 `WM_ERASEBKGND`、保持 `Opacity=1.0` 规避 `WS_EX_LAYERED` 冲突、预先 `EnsureHandle` + 同步 `UpdateLayout()`）。
- **跨 Windows 版本三级渲染管线**
  - **Tier 1（Win11 Build ≥ 22621）**：DWM 瞬态亚克力（`DWMSBT_TRANSIENTWINDOW`）+ 原生圆角 + 沉浸暗色模式。
  - **Tier 2（Win11 Build 22000~22620）**：原生圆角与暗色纯色边框（跳过不兼容的全局玻璃扩展）。
  - **Tier 3（Win10 / 关闭桌面合成 / RDP）**：`0px` 直边纯色深灰面板 + `1px` 微亮边框，保证高分屏及动态拉伸下流畅无掉帧。
- **独立线程全局鼠标钩子与全场景避让**
  - `WH_MOUSE_LL` 钩子运行于独立后台 STA 线程原生 `GetMessage` 循环，主线程高负载时不掉钩。
  - 兼容 `WS_EX_TRANSPARENT` 透明覆盖层与 `tooltips_class32` 长文件名气泡；自动避让拖拽/框选、右键菜单（`#32768`）、开始菜单/搜索/控制中心（`Windows.UI.Core.CoreWindow`）、全屏游戏/视频及桌面 `F2` 重命名框。
  - 光标移入浮窗后严格维持显示，跨图标移动与切屏自动作废在途悬停与扫描 `CancellationTokenSource`；支持睡眠唤醒/锁屏解锁自动重装与托盘手动重载。
- **精准跨屏 DPI 与安全扫描管线**
  - `PerMonitorV2` + `longPathAware`，通过 `GetDpiForMonitor` 与 `SetWindowPos` 独占物理定位彻底消除跨屏缩放漂移。
  - 10 秒 TTL 动态刷新桌面物理路径（支持 OneDrive 桌面接管）、`IShellLinkW.GetIDList` PIDL 回退、`GetPrivateProfileSectionW` 原生 INI 读取与 `desktop.ini` `Ticks` 图标缓存校验。
  - 放行 WSL2 / WebDAV、350ms 严格 SMB 离线熔断；统一后台 `StaShellWorker` 单 STA 线程顺序安全执行 `IShellItemImageFactory`（`SIIGBF_INCACHEONLY` 防云端水合）与 `SHGetFileInfo` 图标提取。

## 环境与编译发布

- **运行环境**：Windows 10 / Windows 11（`x64` / `arm64`），.NET 10.0 Desktop Runtime（轻量单文件模式依赖系统运行时；离线独立包模式无需预装）。
- **发布配置文件**位于 `Properties/PublishProfiles/`：
  ```powershell
  # 轻量单文件发布（win-x64）
  dotnet publish FolderPeek.csproj -p:PublishProfile=LightweightSingleFile-win-x64

  # 离线独立包发布（win-x64，零依赖绿色目录）
  dotnet publish FolderPeek.csproj -p:PublishProfile=OfflineSelfContained-win-x64
  ```
