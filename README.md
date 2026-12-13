# FolderPeek

**FolderPeek**（v1.3.2）是一款面向 Windows 10 / Windows 11 的轻量级桌面文件夹悬浮速览工具。当鼠标悬停于桌面文件夹图标（支持普通目录、指向特殊系统文件夹的 `PIDL .lnk` 快捷方式、本地化子目录及 WSL2/WebDAV 快捷方式）时，软件在不抢占当前活动窗口焦点的前提下，即时弹出自适应悬浮卡片展示目录内容，支持宫格速览、3 列虚拟化瀑布流滚动浏览以及突破前景锁的防穿透双击启动。

## 核心特性

- **无焦点悬浮与零白闪体验**
  - 三重无焦点防护（`ShowActivated=False`、`WS_EX_NOACTIVATE`、`WM_MOUSEACTIVATE -> MA_NOACTIVATE`），不打断当前输入焦点。
  - 四道零白闪防线（`NULL_BRUSH` 类画刷、拦截 `WM_ERASEBKGND`、保持 `Opacity=1.0` 规避 `WS_EX_LAYERED` 冲突、预先 `EnsureHandle` + 同步 `UpdateLayout()`）。
- **跨 Windows 版本三级渲染管线**
  - **Tier 1（Win11 Build ≥ 22621）**：DWM 瞬态亚克力（`DWMSBT_TRANSIENTWINDOW`）+ 原生圆角 + 沉浸暗色模式。
  - **Tier 2（Win11 Build 22000~22620）**：原生圆角与暗色纯色边框（跳过不兼容的全局玻璃扩展）。
  - **Tier 3（Win10 / 关闭桌面合成 / RDP）**：`0px` 直边纯色深灰面板 + `1px` 微亮边框，流畅无掉帧。
- **独立线程全局鼠标钩子与精准避让**
  - `WH_MOUSE_LL` 钩子运行于独立后台 STA 线程原生消息循环（`PeekMessage` 确保队列就绪），主线程高负载时不掉钩。
  - 兼容 `WS_EX_TRANSPARENT` 透明穿透层与 `tooltips_class32` 长文件名气泡，并通过 UIA 非零父句柄宿主复检杜绝普通窗口误弹窗。
  - 避让拖拽/框选、右键菜单（`#32768`）、现代弹出面板（`CoreWindow` / `XamlExplorerHostIslandWindow` / `TopLevelWindowForOverflowXamlIsland`）、同屏非最大化无标题栏全屏应用及桌面 `F2` 重命名框。
  - 支持睡眠唤醒/锁屏解锁自动重装、显示器热插拔（`DisplaySettingsChanged`）自动重置及托盘手动重载。
- **高性能虚拟化、双 STA 队列与安全扫描**
  - 瀑布流采用 `ItemRow` + `VirtualizingStackPanel (Recycling)` + `INotifyPropertyChanged` 按需异步加载图标，配合单步原子 `SetWindowPos` 展开与真实工作区/安全凸包同步，以及精确触摸板滚轮比例换算。
  - `StaIconWorker` 与 `StaThumbnailWorker` 双 STA 线程分离隔离，彻底消除慢速缩略图扩展对常规图标的队头阻塞。
  - 上游与扫描双层拦截离线映射盘/SMB（放行 WSL2/WebDAV，`350ms` 严格熔断并清理 `TcpClient`）；支持 `.lnk` 环境变量展开、`PIDL` 回退、一级子目录 `desktop.ini` 本地化（跳过 `FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS` 云占位符）。

## 环境与编译发布

- **运行环境**：Windows 10 / Windows 11（`x64` / `arm64`），.NET 10.0 Desktop Runtime（轻量单文件模式依赖系统运行时；离线独立包模式无需预装）。
- **发布配置文件**位于 `Properties/PublishProfiles/`：
  ```powershell
  # 轻量单文件发布（win-x64）
  dotnet publish FolderPeek.csproj -p:PublishProfile=LightweightSingleFile-win-x64

  # 离线独立包发布（win-x64，零依赖绿色目录）
  dotnet publish FolderPeek.csproj -p:PublishProfile=OfflineSelfContained-win-x64
  ```
