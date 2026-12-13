# FolderPeek

**FolderPeek** 是一款面向 Windows 10 / Windows 11 的轻量级桌面文件夹悬浮速览工具。当鼠标悬停于桌面文件夹图标（包括指向文件夹或系统个人目录的 `.lnk` 快捷方式、本地化桌面目录）时，软件在不抢占当前活动窗口焦点的前提下，即时弹出自适应悬浮卡片展示目录内容，支持宫格速览、瀑布流全量滚动浏览以及双击启动文件或打开原目录。

## 核心特性

- **无焦点悬浮与零白闪体验**
  - 三重无焦点防护（`ShowActivated=False`、`WS_EX_NOACTIVATE`、`WM_MOUSEACTIVATE -> MA_NOACTIVATE`），不打断当前输入焦点。
  - 四道零白闪防线（`NULL_BRUSH` 类画刷、拦截 `WM_ERASEBKGND`、规避 `WS_EX_LAYERED` 透明度冲突、预先 `EnsureHandle` + 同步 `UpdateLayout()`）。
- **跨 Windows 版本三级渲染管线**
  - **Tier 1（Win11 Build ≥ 22621）**：DWM 瞬态亚克力（`DWMSBT_TRANSIENTWINDOW`）+ 原生圆角 + 沉浸暗色模式。
  - **Tier 2（Win11 Build 22000~22620）**：原生圆角与暗色纯色边框（跳过不兼容的全局玻璃扩展）。
  - **Tier 3（Win10 / 关闭桌面合成 / RDP）**：纯色深灰直边面板，保证高分屏及动态拉伸下流畅无掉帧。
- **独立线程全局鼠标钩子与全场景避让**
  - `WH_MOUSE_LL` 钩子运行于独立后台 STA 线程原生 `GetMessage` 循环，主线程高负载时不掉钩。
  - 自动避让鼠标拖拽/框选、右键菜单（`#32768`）、开始菜单/搜索/控制中心（`Windows.UI.Core.CoreWindow`）、全屏游戏/视频及桌面 `F2` 重命名框。
  - 监听系统休眠唤醒（`PowerModes.Resume`）与锁屏解锁（`SessionUnlock`）自动重装钩子，托盘菜单支持手动重载。
- **精准跨屏 DPI 与安全扫描管线**
  - `PerMonitorV2` + `longPathAware`，通过 `GetDpiForMonitor` 与隐藏态 `SetWindowPos` 预迁移消除跨缩放比屏幕首次弹窗跳动。
  - 支持 `.lnk` PIDL 回退解析、`desktop.ini` `[LocalizedFileNames]` 本地化映射及自定义文件夹 `.ico` 图标。
  - 离线网络驱动器 / UNC 快速熔断防阻塞；单次 `WIN32_FIND_DATA` 枚举及独立 STA 线程 `SIIGBF_INCACHEONLY` 防云端占位符水合下载。

## 环境与编译发布

- **运行环境**：Windows 10 / Windows 11（`x64` / `arm64`），.NET 10.0 Desktop Runtime（轻量单文件模式依赖系统运行时；离线独立包模式无需预装）。
- **配置发布配置文件**位于 `Properties/PublishProfiles/`：
  ```powershell
  # 轻量单文件发布（win-x64）
  dotnet publish FolderPeek.csproj -p:PublishProfile=LightweightSingleFile-win-x64

  # 离线独立包发布（win-x64，零依赖绿色目录）
  dotnet publish FolderPeek.csproj -p:PublishProfile=OfflineSelfContained-win-x64
  ```
