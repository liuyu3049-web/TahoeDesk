<p align="center">
  <img src="assets/logo.png" width="128" height="128" alt="TahoeDesk Logo" />
</p>

<h1 align="center">TahoeDesk</h1>

<p align="center">
  面向 Windows 11 的轻量级 <b>macOS Tahoe (26+) 液态玻璃（Liquid Glass）</b> 桌面壳<br/>
  纯 C# <code>.NET 8</code> + WPF + DXGI / Direct3D 11 HLSL 着色器 · 零 DLL 注入 · 看门狗自愈保护
</p>

---

- **零 DLL 注入**：不注入 `explorer.exe` 或任何第三方进程，不修改系统文件，无需管理员权限。
- **看门狗自愈保护**：独立 `TahoeDesk.Watchdog.exe` 守护进程，异常崩溃或强杀时毫秒级自动恢复 Windows 原生任务栏与自动隐藏状态。
- **低占用高流畅**：共享单次编译的 D3D11 HLSL 液态玻璃管线、按需懒加载 DXGI 抓屏、关闭弹窗/启动台自动释放显存与视觉树、常驻运存低至约 **35–45 MB**。

---

## 核心特性

### 1. 顶部全局菜单栏（Menu Bar）
- **左侧**：
  - 左键点击 Windows 图标：详尽「关于本机」（芯片、GPU、内存、显示器、系统与 TahoeDesk 版本）、系统设置、强制退出、睡眠/重启/关机/锁屏/注销、退出 TahoeDesk。
  - **右键点击 Windows 图标**：完整原版 Windows 11 开始右键菜单（Win+X：已安装的应用、设备管理器、磁盘管理、终端/管理员终端、任务管理器、运行、桌面等）。
  - **静默前台应用全局菜单**：自动提取当前活动窗口菜单（Win32 `GetMenu` → 静态 UIA → 高频应用 JSON 配置表 → 通用菜单），并支持双击自绘标题栏（如微信/中建通）纵向铺满工作区。
- **右侧**：
  - **零注入系统托盘**：支持 `Shift + 左键` 在顶栏与折叠收纳区之间自由切换，折叠区支持拖拽排序与一键重同步，自动隐藏冗余系统电源/声音图标。
  - **实时输入法与大小写指示**（`中` / `英` / `⇪A`）：左键切换中英文，右键切换键盘布局。
  - **电池与电源模式**：电池胶囊内嵌百分比显示，支持一键切换最佳能效 / 平衡 / 最佳性能电源计划。
  - **控制中心（Control Center）**：后台预热秒开；Wi-Fi 列表直连、蓝牙开关与设备列表、流畅亮度/音量滑块、**声音输出设备一键切换与分应用音量合成器**、WinRT 媒体播放卡片、调度中心 (`Win+Tab`)、深浅主题切换。
  - **悬停滚轮调音量 + macOS 液态玻璃音量 HUD**：鼠标悬停在顶栏「控制中心」图标区域上下滚动滚轮即可全局微调音量（不依赖窗口焦点），联动 macOS 风格音量 OSD 浮层。
  - **右侧通知中心抽屉**：点击时间顺滑滑出，内置实时未读/历史通知汇总与交互式月历（无消息时自动紧凑收起）；打开其他顶栏弹窗时自动收起，抽屉展开时不重复弹出右上角小提示。

### 2. 底部程序坞（Dock）
- **120fps 高斯波浪放大 + 弹簧弹跳 + 实时 DXGI 液态玻璃胶囊**。
- **实时窗口预览**：悬停在已运行应用图标上自动居中弹出 GPU 零拷贝 `DwmRegisterThumbnail` 60fps 实时窗口预览卡片，点击直切、中键/关闭按钮直接关闭窗口。
- **独立多屏智能避让**：每个显示器各自判断最大化/全屏窗口，有最大化或全屏窗口时自动隐藏，鼠标触底顺滑弹出。
- **快捷键直达（`Win + 1 ~ 9`）**：一键快速聚焦或切换对应程序坞应用，并完整保留 `Win+E / Win+D / Win+Shift+S` 等原生组合键。
- **未读消息联动 & Windows 11 Toast 镜像**：自动监听窗口闪烁（`HSHELL_FLASH`）、托盘闪烁以及只读 WPN SQLite WAL 通知日志（实时捕获 Antigravity / Codex / 微信等消息），弹出可配置停留时长的 macOS 右上角横幅；切换到对应前台应用自动消除红点与横幅。
- **废纸篓与文件拖拽**：磨砂质感空/满废纸篓图标，支持将文件拖到废纸篓直接移入回收站、拖拽文件到应用图标打开、拖入固定 `.exe`/`.lnk`/文件夹、下载文件夹堆栈浮窗、向上拖出取消固定、右键启动台弹出原版 Windows 开始菜单。

### 3. 桌面液态玻璃小组件 & 台前调度（Stage Manager）
- **桌面液态玻璃小组件**（可选开启，关闭时 0 字节占用）：固定于桌面底层（`HWND_BOTTOM`），由苹果日历 + 模拟时钟双联卡、三环系统监控卡（CPU / 内存 / 系统盘 + 实时网速）与超椭圆贴合备忘录卡组成，支持整组自由拖拽并持久化位置。
- **台前调度（Stage Manager）**（可选开启，关闭时 0 字节占用）：屏幕左侧最多 5 张**独立悬浮 GPU 液态玻璃圆角卡片**（卡片间留透明桌面空隙），每张卡片内嵌 60fps `DwmRegisterThumbnail` 实时窗口预览（支持最小化与副屏窗口 MRU 置顶），左键切工作区、`Shift + 点击` 并入当前台前。

### 4. 启动台（Launchpad）、聚焦搜索（Spotlight）、触发角与切换器
- **启动台**（单按 `Win` 键或点击 Dock 启动台）：全量枚举 `shell:AppsFolder`（UWP / MSIX + Win32）与快捷方式，支持自定义行列、右键换图标、主应用筛选、隐藏/恢复、排序、小锁固定、`Ctrl+拖拽` 建文件夹及跨页拖拽排序。
- **聚焦搜索**（`Alt + Space`）：应用模糊与拼音首字母搜索、即时算式计算（回车复制）、系统命令、本地文件索引及网页搜索兜底。
- **macOS 触发角（Hot Corners）**：支持屏幕四角独立配置「调度中心 / 显示桌面 / 启动台 / 通知中心 / 锁定屏幕」，并自带全屏与拖拽防误触。
- **macOS 风格 `Alt + Tab` 应用切换器**（可选开启）：大图标横向毛玻璃切换栏，支持 `Alt + Q` 退出、`Alt + H` 隐藏当前选中应用。

### 5. 动态环境自愈
- 自动监听外接屏热插拔、分辨率与 DPI 缩放变更、锁屏解锁和休眠唤醒，自动重建多屏菜单栏/Dock/AppBar 并恢复 DXGI 液态玻璃采样器。

---

## 运行环境要求

- Windows 11 (22H2 / 23H2 / 24H2，x64)
- [.NET 8 Desktop Runtime (x64)](https://dotnet.microsoft.com/download/dotnet/8.0)（便携版需安装；独立打包版内置运行时）

---

## 从源码构建与打包

```powershell
# 1. 构建 Release
dotnet build TahoeDesk.sln -c Release

# 2. 运行单元测试
dotnet test tests/TahoeDesk.Core.Tests -c Release --no-build

# 3. 打包绿色便携版 ZIP（输出到 dist/TahoeDesk-v1.1.1-win-x64-portable.zip）
.\scripts\build-portable.ps1

# 可选：打包免装 .NET 运行时的独立版本
.\scripts\build-portable.ps1 -SelfContained
```

---

## 应急恢复 Windows 原生任务栏

TahoeDesk 正常退出或异常崩溃时均会自动恢复原生任务栏。如遇极端情况，可运行便携包根目录的 `RestoreTaskbar.cmd` 或执行：

```powershell
TahoeDesk.exe --restore-taskbar
```

---

## 贡献与开源协议

- 欢迎为常用 Windows 应用补充全局菜单配置，详见 [应用菜单配置贡献指南](docs/CONTRIBUTING-MENU-PROFILES.md)。
- 本项目基于 [MIT License](LICENSE) 开源。
