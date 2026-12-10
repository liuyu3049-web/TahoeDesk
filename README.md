<p align="center">
  <img src="assets/logo.png" width="128" height="128" alt="TahoeDesk Logo" />
</p>

<h1 align="center">TahoeDesk</h1>

<p align="center">
  面向 Windows 11 的轻量级 <b>macOS Tahoe (26+) 液态玻璃（Liquid Glass）</b> 桌面壳<br/>
  A lightweight <b>macOS Tahoe (26+) Liquid Glass</b> desktop shell for Windows 11<br/>
  纯 C# <code>.NET 8</code> + WPF + DXGI / Direct3D 11 HLSL · 零 DLL 注入 · 看门狗自愈保护
</p>

<p align="center">
  <a href="#简体中文"><b>简体中文</b></a> &nbsp;|&nbsp; <a href="#english"><b>English</b></a>
</p>

---

<a id="简体中文"></a>

## 简体中文

- **零 DLL 注入**：不注入 `explorer.exe` 或任何第三方进程，不修改系统文件，标准用户权限即可运行。
- **看门狗自愈保护**：独立 `TahoeDesk.Watchdog.exe` 守护进程，正常退出、异常崩溃或强杀时毫秒级自动恢复 Windows 原生任务栏并关闭自动隐藏。
- **极致丝滑与低资源占用**：独立高优先级 Win32 全局钩子线程（与 UI 渲染解耦）、静止 0 Hz 按需渲染、零堆分配 120fps 悬停放大计算、共享单次编译 D3D11 HLSL 液态玻璃管线、按需懒加载模块与实时窗口透明度调节（`45%–100%`）。

### 核心特性

#### 1. 顶部全局菜单栏（Menu Bar）与灵动胶囊（Dynamic Island）
- **顶部灵动胶囊（可选开关）**：网易云 / QQ 音乐 / Spotify / 浏览器等播放媒体时，在顶栏居中浮现药丸胶囊，集成专辑封面、歌名与纯 GPU 律动频谱条；悬停或点击展开交互控制卡（切歌 / 播放暂停），支持拖入文件直达暂存架；无播放时自动隐藏，0% 闲置占用。
- **统一清晰磨砂弹窗**：所有顶栏下拉菜单、控制中心、电池/日历/托盘弹窗、系统设置、Spotlight、快速预览与文件暂存架统一采用无锯齿 ClearType 锐利排版与通透磨砂卡片，支持在系统设置中自由调节全局透明度（`45%–100%`）。
- **左侧**：
  - 左键点击 Windows 图标：详尽「关于本机」（芯片、GPU、内存、显示器、系统与 TahoeDesk 版本）、系统设置、强制退出、睡眠/重启/关机/锁屏/注销、退出 TahoeDesk。
  - **右键点击 Windows 图标**：完整原版 Windows 11 开始右键菜单（Win+X：已安装的应用、设备管理器、磁盘管理、终端/管理员终端、任务管理器、运行、桌面等）。
  - **静默前台应用全局菜单**：自动提取当前活动窗口菜单（Win32 `GetMenu` → 静态 UIA → 高频应用 JSON 配置表 → 通用菜单，且跳过 Chromium/Electron 应用避免唤醒无障碍引擎），支持双击标题栏纵向贴齐工作区。
- **右侧**：
  - **零注入系统托盘**：支持 `Shift + 左键` 在顶栏与折叠收纳区之间自由切换，折叠区支持拖拽排序与一键重同步，自动隐藏冗余系统电源/声音图标。
  - **实时输入法与大小写指示**（`中` / `英` / `⇪A`）：左键切换中英文，右键切换键盘布局。
  - **电池与电源模式**：电池胶囊内嵌百分比显示，支持一键切换最佳能效 / 平衡 / 最佳性能电源计划。
  - **控制中心（Control Center）**：后台预热秒开；Wi-Fi 列表直连、蓝牙开关与设备列表、流畅亮度/音量滑块、**声音输出设备一键切换与分应用音量合成器**、WinRT 媒体播放卡片、调度中心 (`Win+Tab`)、深浅主题切换。
  - **悬停滚轮调音量 + macOS 液态玻璃音量 HUD**：鼠标悬停在顶栏控制中心区域上下滚动滚轮即可全局微调音量，联动 macOS 风格音量 OSD 浮层。
  - **右侧通知中心抽屉**：点击时间顺滑滑出，内置实时未读/历史通知汇总与交互式月历（无消息时自动紧凑收起）。

#### 2. 底部程序坞（Dock）
- **120fps 高斯波浪放大 + 弹簧弹跳 + 实时 DXGI 液态玻璃胶囊**（兼容静态壁纸与 Wallpaper Engine 动态壁纸）。
- **自动同步原生任务栏固定应用 & 真实图标还原**：首次启动自动导入 Windows 11 任务栏固定应用（设置内支持一键重新同步），自动解包 UWP / MSIX 应用获取真实高清图标与中文名称。
- **实时窗口预览**：悬停在已运行应用图标上自动居中弹出 GPU 零拷贝 `DwmRegisterThumbnail` 60fps 实时窗口预览卡片，点击直切、中键/关闭按钮直接关闭窗口。
- **独立多屏智能避让**：每个显示器各自判断最大化/全屏窗口，有最大化或全屏窗口时自动隐藏，鼠标触底顺滑弹出。
- **快捷键直达（`Win + 1 ~ 9`）**：一键快速聚焦或切换对应程序坞应用，并完整保留 `Win+E / Win+D / Win+Shift+S` 等原生组合键。
- **未读消息联动 & Windows 11 Toast 镜像**：监听窗口闪烁（`HSHELL_FLASH`）、托盘闪烁以及只读 WPN SQLite WAL 通知日志，同一应用未读消息智能去重仅提醒一次；切换到对应前台应用自动消除红点与横幅。
- **废纸篓与文件拖拽**：磨砂质感空/满废纸篓图标，64 位精准检测与秒级清空，支持文件拖入回收站、拖拽文件到应用图标打开、拖入固定 `.exe`/`.lnk`/文件夹、下载文件夹堆栈浮窗、**浏览器/下载工具进度条联动**、向上拖出取消固定、右键启动台弹出原版 Windows 开始菜单。

#### 3. 桌面磨砂小组件与效率工具箱（均可独立开关）
- **7 组桌面小组件**（固定于桌面底层 `HWND_BOTTOM`，关闭即 0 内存）：
  - 苹果日历 + 模拟时钟双联卡、三环性能监控卡（CPU / 内存 / 系统盘 + 实时网速）、随手备忘录、正在播放音乐卡、交互式待办清单（To-Do）、番茄专注钟（25/15/5 分钟）；
  - **完整 macOS 风格天气卡**：彩色高清矢量天气图标，支持在卡片内或系统设置自由切换/搜索全球任意城市（或自动定位），展示实时气温、体感温度、今日最高/最低温、湿度、风向风级、降水概率、紫外线等级、未来 5 小时逐小时预报与未来 3 天渐变温差条预报。
- **窗口磁吸分屏（`Win + Alt + 方向键 / 1~3 / Enter`）**：支持左/右/上/下半屏、三分屏与一键最大化，带半透明吸附预览框，与顶部菜单栏和底部 Dock 严格零缝隙贴合。
- **空格键快速预览（QuickLook）**：在桌面或 Windows 11 资源管理器中选中图片、代码/文本或音视频，轻按 `Space` 即刻预览，再按 `Space` 或 `Esc` 关闭。
- **跨窗口文件暂存架（Dropover 风格）**：拖拽文件时轻摇鼠标呼出悬浮暂存架，跨窗口暂存多批文件后再统一拖出或一键打开。
- **纯净桌面 & 待机大时钟（StandBy）**：一键隐/显桌面图标；支持空闲自动进入或一键预览全屏深邃高对比大时钟。

#### 4. 启动台（Launchpad）、聚焦搜索（Spotlight）、触发角与切换器
- **启动台**（单按 `Win` 键或点击 Dock 启动台）：全量枚举 `shell:AppsFolder`（UWP / MSIX + Win32）与快捷方式，支持自定义行列、右键换图标、主应用筛选、隐藏/恢复、排序、小锁固定、`Ctrl+拖拽` 建文件夹及跨页拖拽排序。
- **聚焦搜索（`Alt + Space`）与剪贴板历史（`Alt + V`）**：应用模糊与拼音首字母搜索、即时算式计算（回车复制）、本地文件索引、网页搜索兜底，以及支持文本/链接/截图预览与一键自动粘贴的剪贴板历史。
- **macOS 触发角（Hot Corners）**：支持屏幕四角独立配置「调度中心 / 显示桌面 / 启动台 / 通知中心 / 锁定屏幕 / 待机大时钟 / 文件暂存架 / 切换纯净桌面」，自带全屏与拖拽防误触。
- **macOS 风格 `Alt + Tab` 应用切换器**（可选开启）：大图标横向毛玻璃切换栏，支持 `Alt + Q` 退出、`Alt + H` 隐藏当前选中应用。

#### 5. 动态环境自愈
- 自动监听外接屏热插拔、分辨率与 DPI 缩放变更、锁屏解锁和休眠唤醒，自动重建多屏菜单栏/Dock/AppBar 并恢复 DXGI 液态玻璃采样器。

### 运行环境要求

- Windows 11 (22H2 / 23H2 / 24H2，x64)
- [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（便携版需安装；独立打包版内置运行时）

### 从源码构建与打包

```powershell
# 1. 构建 Release
dotnet build TahoeDesk.sln -c Release

# 2. 运行单元测试
dotnet test tests/TahoeDesk.Core.Tests -c Release --no-build

# 3. 打包绿色便携版 ZIP（输出到 dist/TahoeDesk-v1.2.3-win-x64-portable.zip）
.\scripts\build-portable.ps1

# 可选：打包免装 .NET 运行时的独立版本
.\scripts\build-portable.ps1 -SelfContained
```

### 应急恢复 Windows 原生任务栏

TahoeDesk 正常退出或异常崩溃时均会自动恢复原生任务栏。如遇极端情况，可运行便携包根目录的 `RestoreTaskbar.cmd` 或执行：

```powershell
TahoeDesk.exe --restore-taskbar
```

### 贡献与开源协议

- 欢迎为常用 Windows 应用补充全局菜单配置，详见 [应用菜单配置贡献指南](docs/CONTRIBUTING-MENU-PROFILES.md)。
- 本项目基于 [MIT License](LICENSE) 开源。

---

<a id="english"></a>

## English

TahoeDesk is a lightweight, native **macOS Tahoe (26+) Liquid Glass** desktop shell for **Windows 11**, built purely with **C# `.NET 8`, WPF, and DXGI / Direct3D 11 HLSL shaders**.

- **Zero DLL Injection**: Never injects into `explorer.exe` or third-party processes, modifies zero system files, and runs under standard user privileges (no Administrator rights required).
- **Watchdog Self-Healing**: Ships with an independent `TahoeDesk.Watchdog.exe` companion process that automatically restores the native Windows taskbar (and disables auto-hide) within milliseconds on exit, crash, or forced termination.
- **Silky-Smooth & Lean Architecture**: Dedicated high-priority Win32 global input-hook thread (decoupled from WPF rendering), demand-driven 0 Hz idle rendering, zero-allocation 120fps hover magnification math, shared compiled D3D11 HLSL Liquid Glass pipeline, lazy-loaded modules, and live customizable window opacity (`45%–100%`).

### Key Features

#### 1. Global Menu Bar & Dynamic Island
- **Top Dynamic Island (Optional)**: Floats a sleek pill centered in the top bar while playing audio/media (Spotify, browsers, NetEase Cloud Music, QQ Music, etc.), featuring album art, track title, and GPU-accelerated live CoreAudio spectrum bars. Hover or click to expand playback controls or drag-and-drop files straight to the File Shelf. Automatically hides at 0% idle CPU when silent.
- **Unified Frosted Glass Popups**: Consistent crisp ClearType typography and translucent frosted cards across all dropdown menus, Control Center, Battery/Calendar/Tray popups, Quick Settings, Spotlight, QuickLook, and File Shelf — with a live **45%–100% opacity slider** in Settings.
- **Left Side**:
  - **Left-click Windows logo**: Detailed *About This PC* dialog (CPU, GPU, RAM, displays, OS & TahoeDesk version), Quick Settings, Force Quit, Sleep / Restart / Shut Down / Lock / Sign Out, and Quit TahoeDesk.
  - **Right-click Windows logo**: Full native Windows 11 Power User (`Win+X`) menu (Installed Apps, Device Manager, Disk Management, Terminal / Admin Terminal, Task Manager, Run, Desktop, etc.).
  - **Silent Foreground App Menu Bar**: Automatically resolves active app menus (Win32 `GetMenu` → Static UIA → curated JSON app profiles → generic fallback, deliberately skipping Chromium/Electron apps so their Accessibility engine is never woken) and supports double-clicking titlebars to dock-safe zoom.
- **Right Side**:
  - **Zero-Injection System Tray Proxy**: `Shift + Left-click` pins/unpins icons between the bar and overflow shelf; drag-to-reorder overflow items; automatic deduplication of redundant system power/audio icons.
  - **Live IME & CapsLock Indicator**: Left-click toggles language conversion mode; right-click cycles keyboard layouts.
  - **Battery & Power Modes**: Inline battery percentage pill with one-click Power Saver / Balanced / High Performance switching.
  - **Control Center**: Background-prewarmed for instant opening; Wi-Fi network switching, Bluetooth toggle & device list, smooth Brightness/Volume sliders, **one-click audio output switcher & per-app volume mixer**, WinRT media card, Task View (`Win+Tab`), and Light/Dark theme toggle.
  - **Hover Scroll Volume & macOS Volume HUD**: Scroll the mouse wheel over the Control Center region to adjust system volume globally without stealing focus, accompanied by a Liquid Glass Volume OSD.
  - **Notification Center Drawer**: Click the clock to slide out unread/historical notifications and an interactive monthly calendar.

#### 2. Bottom Dock
- **120fps Gaussian Magnification, Spring Bounce & Real-Time DXGI Liquid Glass Capsule** (works seamlessly with both static wallpapers and Wallpaper Engine).
- **Native Taskbar Pin Auto-Import & True UWP/MSIX Icons**: Automatically imports your pinned Windows 11 taskbar apps on first launch (plus a 1-click re-import button in Settings) and unwraps `ApplicationFrameHost` windows to their true high-resolution UWP/MSIX icons and names.
- **Live 60fps Window Previews**: Hover over running apps for GPU zero-copy `DwmRegisterThumbnail` live previews with click-to-focus and middle-click/button-to-close.
- **Per-Monitor Smart Auto-Hide**: Independently detects maximized and fullscreen windows on each display; hides cleanly and glides back up when touching the bottom edge.
- **Quick Launch Shortcuts (`Win + 1–9`)**: Instant focus/launch for Dock slots while preserving all native Windows chords (`Win+E`, `Win+D`, `Win+Shift+S`, etc.).
- **Unread Badges & Windows 11 Toast Mirroring**: Monitors `HSHELL_FLASH`, tray icon blinks, and read-only WPN SQLite WAL toast logs with smart per-app deduplication; switching to the app automatically clears dots and banners.
- **Trash & Drag-and-Drop**: Real-time 64-bit Recycle Bin status & fast STA emptying, drag files to Trash to delete, drag files onto app icons to open, drag `.exe`/`.lnk`/folders to pin, Downloads stack popup, **download progress bar overlays**, drag-off to unpin, and right-click Launchpad for the native Start Menu.

#### 3. Desktop Frosted Widgets & Productivity Suite (All Modular)
- **7 Desktop Widgets** (pinned at `HWND_BOTTOM`; 0 RAM when disabled):
  - Calendar + Analog Clock pair, Activity-Ring System Monitor (CPU / RAM / Disk + live network speed), Quick Notes, Now Playing Music card, Interactive To-Do Checklist, Pomodoro Focus Timer (`25/15/5 min`);
  - **Rich macOS Weather Widget**: Multi-color vector weather icons, **interactive city picker & global search** (right on the card or in Settings, plus auto IP geolocation), current & feels-like temperature, daily High/Low, humidity, wind direction & Beaufort scale, precipitation probability, UV index, 5-hour hourly forecast, and 3-day outlook with gradient temperature bars.
- **Window Snapping & Tiling (`Win + Alt + Arrows / 1–3 / Enter`)**: Left/right/top/bottom halves, thirds, and maximize with translucent snap preview — flush-aligned with both the top Menu Bar and bottom Dock with zero gap or overlap.
- **Spacebar QuickLook**: Select images, code/text, or audio/video on the Desktop or in File Explorer and tap `Space` for instant preview (`Space` or `Esc` to dismiss).
- **Floating File Shelf (Dropover-Style)**: Shake the mouse while dragging files to summon a floating shelf for cross-window batch staging.
- **Clean Desktop & StandBy Clock**: One-click hide/show desktop icons; optional idle or on-demand full-screen high-contrast StandBy clock.

#### 4. Launchpad, Spotlight, Hot Corners & App Switcher
- **Launchpad** (tap `Win` key or click Launchpad icon): Enumerates `shell:AppsFolder` (UWP/MSIX + Win32) and shortcuts with customizable grid size, custom icon replacement, hide/restore, lock-to-pin, `Ctrl+Drag` folder creation, and cross-page drag sorting.
- **Spotlight (`Alt + Space`) & Clipboard History (`Alt + V`)**: Fuzzy app & Pinyin initial search, instant math evaluator, local file index, web search fallback, and clipboard history with text/link/screenshot previews and one-click paste.
- **Hot Corners**: Independently assign all four screen corners to Task View, Show Desktop, Launchpad, Notification Center, Lock Screen, StandBy Clock, File Shelf, or Toggle Desktop Icons, with fullscreen and drag suppression.
- **macOS-Style `Alt + Tab` Switcher (Optional)**: Large-icon frosted switcher supporting `Alt + Q` (quit) and `Alt + H` (hide).

#### 5. Dynamic Environment Self-Healing
- Automatically handles display hotplugging, resolution/DPI changes, lock/unlock, and sleep/resume — rebuilding multi-monitor bars/Docks/AppBars and recovering the DXGI glass sampler automatically.

### System Requirements

- Windows 11 (22H2 / 23H2 / 24H2, x64)
- [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0) (required for the portable build; bundled in `-SelfContained` builds)

### Build & Package from Source

```powershell
# 1. Build Release
dotnet build TahoeDesk.sln -c Release

# 2. Run unit tests
dotnet test tests/TahoeDesk.Core.Tests -c Release --no-build

# 3. Package portable ZIP (outputs to dist/TahoeDesk-v1.2.3-win-x64-portable.zip)
.\scripts\build-portable.ps1

# Optional: build self-contained package (no .NET runtime required)
.\scripts\build-portable.ps1 -SelfContained
```

### Emergency Native Taskbar Recovery

TahoeDesk automatically restores the native Windows taskbar on exit or crash. In extreme cases, run `RestoreTaskbar.cmd` in the portable folder or execute:

```powershell
TahoeDesk.exe --restore-taskbar
```

### Contributing & License

- Contributions for app menu profiles are welcome — see [Menu Profile Contributing Guide](docs/CONTRIBUTING-MENU-PROFILES.md).
- Released under the [MIT License](LICENSE).
