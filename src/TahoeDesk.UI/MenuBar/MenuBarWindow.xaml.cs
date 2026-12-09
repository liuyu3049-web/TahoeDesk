using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.MenuEngine;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.SystemStatus;
using TahoeDesk.Core.Tray;
using TahoeDesk.UI.ControlCenter;
using TahoeDesk.UI.Glass;
using TahoeDesk.UI.Tray;

namespace TahoeDesk.UI.MenuBar;

public partial class MenuBarWindow : Window
{
    private readonly MenuBarViewModel _vm = new();
    private readonly SystemStatusProvider _statusProvider = new();
    private readonly MenuCommandDispatcher _dispatcher = new();
    private readonly TahoeDesk.Core.SystemControl.AudioControlService _audioQuickControl = new();
    private readonly TaskbarController _taskbarController;
    private readonly IWindowTracker _windowTracker;
    private readonly DxgiBackdropSampler _sampler;
    private readonly TrayProxyHost _trayProxyHost;
    private readonly GlobalHotkeyManager? _hotkeyManager;
    private readonly LiquidGlassMenuPopup _menuPopup = new();
    private readonly CalendarPopup _calendarPopup = new();
    private readonly TrayOverflowPopup _trayOverflowPopup = new();
    private readonly ControlCenterPopup _controlCenterPopup = new();
    private readonly BatteryPopup _batteryPopup = new();
    private readonly DispatcherTimer _statusTimer;
    private readonly DispatcherTimer _imeTimer;

    private static readonly SolidColorBrush BatteryLowBrush = CreateFrozenBrush(Color.FromRgb(0xFF, 0x3B, 0x30));

    private static SolidColorBrush CreateFrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private MonitorContext _monitor;
    private GlassSettings _settings;
    private IReadOnlyList<TrayDisplayItem> _lastTrayItems = [];
    private Button? _activeMenuButton;
    private uint _taskbarCreatedMsg;
    private uint _shellHookMsg;
    private bool? _lastHasBattery;
    private int _lastBatteryPercent = -1;
    private bool _lastBatteryCharging;
    private int _statusRefreshInFlight;
    private int _imeRefreshInFlight;
    private readonly List<(TrayIconKey Key, Border Tile, Image? IconImage, System.Windows.Shapes.Ellipse? FallbackDot)> _inlineTrayVisuals = [];
    private IReadOnlyList<TrayDisplayItem> _pendingOverflowItems = [];
    private bool _overflowDirty = true;

    public event Action<nint>? WindowFlashDetected;
    public event Action? VolumeWheelZoneChanged;

    public MenuBarWindow(
        MonitorContext monitor,
        TaskbarController taskbarController,
        IWindowTracker windowTracker,
        DxgiBackdropSampler sampler,
        TrayProxyHost trayProxyHost,
        GlassSettings settings,
        bool isDarkMode,
        GlobalHotkeyManager? hotkeyManager = null)
    {
        InitializeComponent();
        _monitor = monitor;
        _taskbarController = taskbarController;
        _windowTracker = windowTracker;
        _sampler = sampler;
        _trayProxyHost = trayProxyHost;
        _hotkeyManager = hotkeyManager;
        _settings = settings;
        DataContext = _vm;

        _menuPopup.Closed += (_, _) => ClearActiveMenuButton();
        _trayOverflowPopup.Closed += (_, _) => TrayOverflowButton.Tag = null;
        _trayOverflowPopup.TrayIconInvoked += HandleTrayIconInvoked;
        _trayOverflowPopup.TrayIconPinToggled += HandleTrayIconPinToggled;
        _trayOverflowPopup.TrayOverflowReordered += HandleTrayOverflowReordered;
        _trayOverflowPopup.ResyncTrayRequested += () => _trayProxyHost.ResyncAllTrayIcons();
        _trayOverflowPopup.NativeTaskbarPeekRequested += ToggleNativeTaskbarPeek;
        _controlCenterPopup.Closed += (_, _) => ControlCenterButton.Tag = null;
        _batteryPopup.Closed += (_, _) => BatteryButton.Tag = null;
        _controlCenterPopup.ThemeChangeRequested += theme => SettingsUpdated?.Invoke(_settings with { Theme = theme });
        ApplySettings(settings, isDarkMode);
        PositionToMonitor(monitor);

        SourceInitialized += OnSourceInitialized;
        SizeChanged += (_, _) => UpdateCachedVolumeWheelZone();
        LocationChanged += (_, _) => UpdateCachedVolumeWheelZone();
        Loaded += (_, _) => UpdateCachedVolumeWheelZone();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _statusTimer.Tick += (_, _) => RefreshSystemStatusAsync();
        _statusTimer.Start();

        // Reduced background IME fallback poll (immediate updates driven by foreground switch & Shift/CapsLock/Space keyups!)
        _imeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
        _imeTimer.Tick += (_, _) => RefreshImeBadgeAsync();
        _imeTimer.Start();

        RefreshSystemStatusAsync();

        if (monitor.IsPrimary)
        {
            _ = System.Threading.Tasks.Task.Run(async () =>
            {
                await System.Threading.Tasks.Task.Delay(1500).ConfigureAwait(false);
                _controlCenterPopup.PrewarmInBackground();
            });
        }
    }

    public nint Hwnd => new WindowInteropHelper(this).Handle;

    public event Action? SpotlightRequested;
    public event Action? ControlCenterRequested;
    public event Action? NotificationCenterRequested;
    public event Action? OtherPopupOpening;
    public event Action? SettingsRequested;
    public event Action? RestoreNativeTaskbarRequested;
    public event Action<GlassSettings>? SettingsUpdated;

    public void ApplySettings(GlassSettings settings, bool isDarkMode)
    {
        _settings = settings;
        _vm.ApplySettings(settings, isDarkMode);
        if (settings.ShowMenuBarBackground)
        {
            ApplyBarFrostAppearance(settings.OpacityPreset, isDarkMode);
            BarFrostBackdrop.Visibility = Visibility.Visible;
        }
        else
        {
            BarFrostBackdrop.Visibility = Visibility.Collapsed;
        }
        _menuPopup.ConfigureVisuals(_sampler, settings.OpacityPreset, isDarkMode);
        _calendarPopup.ConfigureVisuals(_sampler, settings.OpacityPreset, isDarkMode);
        _trayOverflowPopup.ConfigureVisuals(_sampler, settings.OpacityPreset, isDarkMode);
        _controlCenterPopup.ConfigureVisuals(_sampler, settings, isDarkMode);
        _batteryPopup.ConfigureVisuals(_sampler, settings.OpacityPreset, isDarkMode);
        WifiBarButton.Visibility = settings.ShowMenuBarWifiIcon ? Visibility.Visible : Visibility.Collapsed;
        UpdateTopBarInk(settings.ShowMenuBarBackground, isDarkMode);
        RebuildTrayVisuals();
    }

    private void ApplyBarFrostAppearance(GlassOpacityPreset preset, bool isDarkMode)
    {
        byte alpha = (preset, isDarkMode) switch
        {
            (GlassOpacityPreset.Clear, true) => 0x82,
            (GlassOpacityPreset.Balanced, true) => 0xA8,
            (GlassOpacityPreset.Frosted, true) => 0xCC,
            (GlassOpacityPreset.Clear, false) => 0x9C,
            (GlassOpacityPreset.Balanced, false) => 0xBE,
            _ => 0xDC
        };

        var topColor = isDarkMode
            ? Color.FromArgb((byte)Math.Min(255, alpha + 12), 0x1D, 0x20, 0x29)
            : Color.FromArgb((byte)Math.Min(255, alpha + 12), 0xFB, 0xFC, 0xFF);
        var botColor = isDarkMode
            ? Color.FromArgb(alpha, 0x14, 0x16, 0x1E)
            : Color.FromArgb(alpha, 0xEE, 0xF1, 0xF7);
        var bg = new LinearGradientBrush(topColor, botColor, 90);
        bg.Freeze();

        var border = new SolidColorBrush(isDarkMode
            ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x22, 0x00, 0x00, 0x00));
        border.Freeze();

        BarFrostBackdrop.Background = bg;
        BarFrostBackdrop.BorderBrush = border;
    }

    public void UpdateTrayItems(IReadOnlyList<TrayDisplayItem> items)
    {
        _lastTrayItems = items;
        RebuildTrayVisuals();
    }

    public void TriggerImmediateImeRefresh()
    {
        Dispatcher.BeginInvoke(() => RefreshImeBadgeAsync());
    }

    public ScreenRect GetCachedVolumeWheelZone()
    {
        lock (_volumeZoneGate) { return _cachedVolumeZonePx; }
    }

    public void DismissPopups()
    {
        if (!_menuPopup.IsOpen && !_calendarPopup.IsOpen && !_trayOverflowPopup.IsOpen
            && !_controlCenterPopup.IsOpen && !_batteryPopup.IsOpen)
        {
            return;
        }
        Dispatcher.InvokeAsync(() =>
        {
            _menuPopup.IsOpen = false;
            _calendarPopup.IsOpen = false;
            _trayOverflowPopup.IsOpen = false;
            _controlCenterPopup.IsOpen = false;
            _batteryPopup.IsOpen = false;
        });
    }

    public void EnsureTopmost()
    {
        if (!IsVisible) return;
        // Never promote above an active topmost window (e.g. screenshot overlays like WeChat Alt+A / Snipaste / Win+Shift+S!)
        nint fg = WindowTracker.GetCurrentForegroundHwnd();
        if (fg != 0 && WindowTracker.IsWindowTopmost(fg)) return;
        var hwnd = Hwnd;
        if (hwnd != 0)
        {
            WindowInteropHelperEx.EnsureTopmost(hwnd);
        }
    }

    private bool _useDarkTopBarInk;

    private void UpdateTopBarInk(bool showGlassBackground, bool isDarkMode)
    {
        // Authentic macOS behavior: transparent Menu Bar ALWAYS renders crisp pure white text & icons
        // over a subtle top readability scrim; solid frosted glass bar adapts to Light/Dark mode.
        TopReadabilityScrim.Visibility = showGlassBackground ? Visibility.Collapsed : Visibility.Visible;
        bool useDarkInk = showGlassBackground && !isDarkMode;
        bool inkChanged = _useDarkTopBarInk != useDarkInk;
        _useDarkTopBarInk = useDarkInk;

        var fgBrush = new System.Windows.Media.SolidColorBrush(
            useDarkInk
                ? System.Windows.Media.Color.FromArgb(0xF4, 0x10, 0x11, 0x16)
                : System.Windows.Media.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
        var hoverBrush = new System.Windows.Media.SolidColorBrush(
            useDarkInk
                ? System.Windows.Media.Color.FromArgb(0x1E, 0x00, 0x00, 0x00)
                : System.Windows.Media.Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF));
        var activeBrush = new System.Windows.Media.SolidColorBrush(
            useDarkInk
                ? System.Windows.Media.Color.FromArgb(0x32, 0x00, 0x00, 0x00)
                : System.Windows.Media.Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF));
        var invBrush = new System.Windows.Media.SolidColorBrush(
            useDarkInk
                ? System.Windows.Media.Color.FromRgb(0xF5, 0xF5, 0xF7)
                : System.Windows.Media.Color.FromRgb(0x1C, 0x1C, 0x1E));
        fgBrush.Freeze();
        hoverBrush.Freeze();
        activeBrush.Freeze();
        invBrush.Freeze();

        Resources["MenuBarForegroundBrush"] = fgBrush;
        Resources["MenuBarHoverBrush"] = hoverBrush;
        Resources["MenuBarActiveBrush"] = activeBrush;
        Resources["MenuBarInverseDotBrush"] = invBrush;
        _lastBatteryPercent = -1; // Force BatteryFillBar to pick up updated theme ink on next tick

        if (inkChanged && _lastTrayItems.Count > 0)
        {
            RebuildTrayVisuals();
        }
    }

    private void OnUserPreferenceChanged(object? sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        if (e.Category is Microsoft.Win32.UserPreferenceCategory.Desktop or Microsoft.Win32.UserPreferenceCategory.General)
        {
            Dispatcher.InvokeAsync(() => UpdateTopBarInk(_vm.ShowMenuBarBackground, _vm.IsDarkMode));
        }
    }

    public void UpdateMenuSnapshot(MenuBarSnapshot snapshot)
    {
        Dispatcher.InvokeAsync(() => _vm.ApplyMenuSnapshot(snapshot));
    }

    public void PositionToMonitor(MonitorContext monitor)
    {
        _monitor = monitor;
        Left = monitor.Bounds.Left / monitor.DpiScale;
        Top = monitor.Bounds.Top / monitor.DpiScale;
        Width = monitor.WidthDip;

        // If the display already has a top reserved work-area strip (e.g. 32 DIP), match its exact height
        // so the Liquid Glass top menu bar sits 0px flush against maximized windows with zero gap.
        double workTopDip = monitor.WorkArea.Width > 0
            ? (monitor.WorkArea.Top - monitor.Bounds.Top) / monitor.DpiScale
            : 0;
        Height = workTopDip >= 28.0 && workTopDip <= 40.0 ? Math.Round(workTopDip) : 28.0;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = Hwnd;
        WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
        _menuPopup.OwnerAnchorHwnd = hwnd;
        _calendarPopup.OwnerAnchorHwnd = hwnd;
        _trayOverflowPopup.OwnerAnchorHwnd = hwnd;
        _controlCenterPopup.OwnerAnchorHwnd = hwnd;
        _batteryPopup.OwnerAnchorHwnd = hwnd;

        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        if (_monitor.IsPrimary)
        {
            _shellHookMsg = RegisterWindowMessageW("SHELLHOOK");
            RegisterShellHookWindow(hwnd);
        }
        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x020A /* WM_MOUSEWHEEL */)
        {
            int xPx = (short)(lParam.ToInt64() & 0xFFFF);
            int yPx = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            if (IsScreenPointInVolumeWheelZone(xPx, yPx))
            {
                short wheelDelta = unchecked((short)((wParam.ToInt64() >> 16) & 0xFFFF));
                int step = wheelDelta > 0 ? 4 : -4;
                _ = System.Threading.Tasks.Task.Run(() => _audioQuickControl.StepVolumePercent(step));
                handled = true;
                return 0;
            }
        }

        if (_hotkeyManager is not null && _hotkeyManager.ProcessWndProc(msg, wParam))
        {
            handled = true;
            return 0;
        }

        if (_shellHookMsg != 0 && (uint)msg == _shellHookMsg)
        {
            int code = unchecked((int)wParam);
            if (code == 0x8006 /* HSHELL_FLASH */ && lParam != 0)
            {
                WindowFlashDetected?.Invoke(lParam);
            }
            else if (code is 1 /* HSHELL_WINDOWCREATED */ or 2 /* HSHELL_WINDOWDESTROYED */ or 6 /* HSHELL_REDRAW */)
            {
                (_windowTracker as WindowTracker)?.NotifyShellWindowEvent(foregroundChanged: false);
            }
            else if (code is 4 /* HSHELL_WINDOWACTIVATED */ or 0x8004 /* HSHELL_RUDEAPPACTIVATED */)
            {
                (_windowTracker as WindowTracker)?.NotifyShellWindowEvent(foregroundChanged: true);
            }
        }

        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg && !_trayProxyHost.IsSelfBroadcastActive)
        {
            _taskbarController.HandleExplorerRestart();
            if (_monitor.IsPrimary)
            {
                _trayProxyHost.HandleExternalExplorerRestart();
            }
        }
        return 0;
    }

    private void RefreshImeBadgeAsync()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _imeRefreshInFlight, 1, 0) != 0) return;
        nint targetHwnd = _vm.ActiveTargetHwnd;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                string badge = _statusProvider.CaptureImeBadgeOnly(targetHwnd);
                Dispatcher.InvokeAsync(() =>
                {
                    if (!string.Equals(_vm.InputMethodLabel, badge, StringComparison.Ordinal))
                    {
                        _vm.InputMethodLabel = badge;
                    }
                });
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _imeRefreshInFlight, 0);
            }
        });
    }

    private void RefreshSystemStatusAsync()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _statusRefreshInFlight, 1, 0) != 0) return;
        nint targetHwnd = _vm.ActiveTargetHwnd;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                var status = _statusProvider.Capture(targetHwnd);
                Dispatcher.InvokeAsync(() => ApplyCapturedSystemStatus(status));
            }
            catch { }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _statusRefreshInFlight, 0);
            }
        });
    }

    private void ApplyCapturedSystemStatus(TahoeDesk.Core.SystemStatus.SystemStatusSnapshot status)
    {
        _vm.ApplySystemStatus(status);

        if (_lastHasBattery == status.HasBattery
            && _lastBatteryPercent == status.BatteryPercent
            && _lastBatteryCharging == status.IsCharging)
        {
            return;
        }

        bool batteryVisChanged = _lastHasBattery != status.HasBattery;
        _lastHasBattery = status.HasBattery;
        _lastBatteryPercent = status.BatteryPercent;
        _lastBatteryCharging = status.IsCharging;

        BatteryButton.Visibility = status.HasBattery ? Visibility.Visible : Visibility.Collapsed;
        if (batteryVisChanged) UpdateCachedVolumeWheelZone();
        if (status.HasBattery)
        {
            BatteryPercentText.Text = $"{status.BatteryPercent}";
            BatteryFillScale.ScaleX = Math.Clamp(status.BatteryPercent / 100.0, 0.0, 1.0);
            var fgBrush = Resources["MenuBarForegroundBrush"] as Brush ?? Brushes.White;
            var invBrush = Resources["MenuBarInverseDotBrush"] as Brush ?? Brushes.Black;
            // Edge-to-edge solid monochrome fill inside battery pill with crisp inverted cutout percentage!
            if (status.BatteryPercent <= 15 && !status.IsCharging)
            {
                BatteryFillBar.Background = BatteryLowBrush;
                BatteryFillBar.Opacity = 0.95;
                BatteryPercentText.Foreground = fgBrush;
            }
            else
            {
                BatteryFillBar.Background = fgBrush;
                BatteryFillBar.Opacity = 1.0;
                BatteryPercentText.Foreground = status.BatteryPercent >= 45 ? invBrush : fgBrush;
            }
            BatteryButton.ToolTip = status.IsCharging
                ? $"电池 {status.BatteryPercent}%（正在充电）"
                : $"电池 {status.BatteryPercent}%（点击切换电源模式）";
        }
    }

    private void OnWinLogoClick(object sender, RoutedEventArgs e) => ToggleMenu(WinLogoButton, BuildWinSystemMenu());

    private void OnWinLogoRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenMenu(WinLogoButton, BuildWinPowerUserMenu());
    }

    private void OnBarBackgroundClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == RootGrid)
        {
            _menuPopup.IsOpen = false;
            _calendarPopup.IsOpen = false;
            _trayOverflowPopup.IsOpen = false;
            _controlCenterPopup.IsOpen = false;
        }
    }

    private void OnWinLogoHover(object sender, MouseEventArgs e)
    {
        if (_menuPopup.IsOpen && _activeMenuButton != WinLogoButton)
        {
            OpenMenu(WinLogoButton, BuildWinSystemMenu());
        }
    }

    private void OnActiveAppClick(object sender, RoutedEventArgs e) => ToggleMenu(ActiveAppButton, BuildActiveAppMenu());

    private void OnActiveAppHover(object sender, MouseEventArgs e)
    {
        if (_menuPopup.IsOpen && _activeMenuButton != ActiveAppButton)
        {
            OpenMenu(ActiveAppButton, BuildActiveAppMenu());
        }
    }

    private void OnDynamicMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.DataContext is MenuNode node)
        {
            var entries = LiquidGlassMenuPopup.FromMenuNodes(node.Children, InvokeMenuNode);
            ToggleMenu(btn, entries);
        }
    }

    private void OnDynamicMenuHover(object sender, MouseEventArgs e)
    {
        if (_menuPopup.IsOpen && sender is Button btn && btn != _activeMenuButton && btn.DataContext is MenuNode node)
        {
            var entries = LiquidGlassMenuPopup.FromMenuNodes(node.Children, InvokeMenuNode);
            OpenMenu(btn, entries);
        }
    }

    private void ToggleMenu(Button button, IReadOnlyList<PopupMenuEntry> entries)
    {
        if (_menuPopup.IsOpen && _activeMenuButton == button)
        {
            _menuPopup.IsOpen = false;
            return;
        }
        OpenMenu(button, entries);
    }

    private void OpenMenu(Button button, IReadOnlyList<PopupMenuEntry> entries)
    {
        _calendarPopup.IsOpen = false;
        _trayOverflowPopup.IsOpen = false;
        _controlCenterPopup.IsOpen = false;
        OtherPopupOpening?.Invoke();
        ClearActiveMenuButton();
        _activeMenuButton = button;
        button.Tag = "Active";

        _menuPopup.PlacementTarget = button;
        _menuPopup.HorizontalOffset = -8;
        _menuPopup.VerticalOffset = 2;
        _menuPopup.Populate(entries, _vm.IsDarkMode);
        _menuPopup.IsOpen = true;
    }

    private void ClearActiveMenuButton()
    {
        if (_activeMenuButton is not null)
        {
            _activeMenuButton.Tag = null;
            _activeMenuButton = null;
        }
    }

    private void InvokeMenuNode(MenuNode node)
    {
        if (node.Action is null) return;
        _dispatcher.Dispatch(_vm.ActiveTargetHwnd, node.Action);
    }

    private IReadOnlyList<PopupMenuEntry> BuildWinSystemMenu() =>
    [
        new("关于本机", OnClick: () => new AboutPcDialog(_sampler, _vm.OpacityPreset, _vm.IsDarkMode).Show()),
        new(string.Empty, IsSeparator: true),
        new("系统设置…", OnClick: () => SettingsRequested?.Invoke()),
        new("Windows 设置…", OnClick: () => LaunchUri("ms-settings:")),
        new("Microsoft Store…", OnClick: () => LaunchUri("ms-windows-store:")),
        new(string.Empty, IsSeparator: true),
        new("强制退出…", "Ctrl+Shift+Esc", OnClick: () => new ForceQuitWindow(_windowTracker, _sampler, _vm.OpacityPreset, _vm.IsDarkMode).Show()),
        new(string.Empty, IsSeparator: true),
        new("睡眠", OnClick: () => SetSuspendState(false, false, false)),
        new("重新启动…", OnClick: () => Process.Start(new ProcessStartInfo("shutdown", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false })),
        new("关机…", OnClick: () => Process.Start(new ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false })),
        new(string.Empty, IsSeparator: true),
        new("锁定屏幕", "Win+L", OnClick: () => LockWorkStation()),
        new("注销当前用户…", OnClick: () => ExitWindowsEx(0, 0)),
        new(string.Empty, IsSeparator: true),
        new("退出 TahoeDesk", OnClick: () => RestoreNativeTaskbarRequested?.Invoke())
    ];

    private IReadOnlyList<PopupMenuEntry> BuildWinPowerUserMenu() =>
    [
        new("已安装的应用", OnClick: () => LaunchUri("ms-settings:appsfeatures")),
        new("电源选项", OnClick: () => LaunchUri("ms-settings:powersleep")),
        new("事件查看器", OnClick: () => LaunchProcess("eventvwr.msc")),
        new("系统", OnClick: () => LaunchUri("ms-settings:about")),
        new("设备管理器", OnClick: () => LaunchProcess("devmgmt.msc")),
        new("网络连接", OnClick: () => LaunchProcess("ncpa.cpl")),
        new("磁盘管理", OnClick: () => LaunchProcess("diskmgmt.msc")),
        new("计算机管理", OnClick: () => LaunchProcess("compmgmt.msc")),
        new("终端", OnClick: () => LaunchTerminal(asAdmin: false)),
        new("终端 (管理员)", OnClick: () => LaunchTerminal(asAdmin: true)),
        new(string.Empty, IsSeparator: true),
        new("任务管理器", "Ctrl+Shift+Esc", OnClick: () => LaunchProcess("taskmgr.exe")),
        new("设置", "Win+I", OnClick: () => LaunchUri("ms-settings:")),
        new("文件资源管理器", "Win+E", OnClick: () => LaunchProcess("explorer.exe")),
        new("搜索", "Win+S", OnClick: () => SendWinChord(0x53 /* S */)),
        new("运行", "Win+R", OnClick: () => LaunchProcess("explorer.exe", "shell:::{2559a1f3-21d7-11d4-bdaf-00c04f60b9f0}")),
        new(string.Empty, IsSeparator: true),
        new("睡眠", OnClick: () => SetSuspendState(false, false, false)),
        new("重新启动", OnClick: () => Process.Start(new ProcessStartInfo("shutdown", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false })),
        new("关机", OnClick: () => Process.Start(new ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false })),
        new("注销", OnClick: () => ExitWindowsEx(0, 0)),
        new(string.Empty, IsSeparator: true),
        new("桌面", "Win+D", OnClick: () => SendWinChord(0x44 /* D */))
    ];

    private IReadOnlyList<PopupMenuEntry> BuildActiveAppMenu() =>
    [
        new($"关于 {_vm.ActiveAppName}", IsEnabled: false),
        new(string.Empty, IsSeparator: true),
        new($"隐藏 {_vm.ActiveAppName}", OnClick: () => _dispatcher.Dispatch(_vm.ActiveTargetHwnd, new MenuInvokeAction(MenuActionKind.WindowCommand, WindowOp: "minimize"))),
        new(string.Empty, IsSeparator: true),
        new($"退出 {_vm.ActiveAppName}", "Alt+F4", OnClick: () => _dispatcher.Dispatch(_vm.ActiveTargetHwnd, new MenuInvokeAction(MenuActionKind.WindowCommand, WindowOp: "close")))
    ];

    private void RebuildTrayVisuals()
    {
        var records = _lastTrayItems.Select(i => i.Record).ToList();
        var bitmapByKey = _lastTrayItems.ToDictionary(i => i.Record.Key, i => i);
        var (barRecs, overflowRecs) = TrayIconRegistry.PartitionForMenuBar(
            records,
            _settings.PinnedTrayIconKeys,
            defaultInlineCount: 4,
            overflowOrderKeys: _settings.OverflowTrayOrderKeys);

        // Fast in-place update when the ordered set of inline tray icon keys is unchanged
        // (eliminates WPF visual-tree teardown & recreation on every 2Hz WeChat/QQ tray blink!)
        bool canUpdateInPlace = barRecs.Count == _inlineTrayVisuals.Count;
        if (canUpdateInPlace)
        {
            for (int i = 0; i < barRecs.Count; i++)
            {
                var item = bitmapByKey[barRecs[i].Key];
                bool hasImg = item.IconBitmap is not null;
                var cur = _inlineTrayVisuals[i];
                if (!cur.Key.Equals(barRecs[i].Key) || (hasImg != (cur.IconImage is not null)))
                {
                    canUpdateInPlace = false;
                    break;
                }
            }
        }

        if (canUpdateInPlace)
        {
            for (int i = 0; i < barRecs.Count; i++)
            {
                var item = bitmapByKey[barRecs[i].Key];
                var (_, tile, iconImg, fallbackDot) = _inlineTrayVisuals[i];
                tile.Tag = item;
                string tip = string.IsNullOrWhiteSpace(item.Record.Tooltip) ? "托盘应用" : item.Record.Tooltip;
                if (!Equals(tile.ToolTip, tip)) tile.ToolTip = tip;

                if (iconImg is not null && item.IconBitmap is not null)
                {
                    var monoBmp = ConvertInlineTrayBitmap(item);
                    if (!ReferenceEquals(iconImg.Source, monoBmp)) iconImg.Source = monoBmp;
                    iconImg.Opacity = item.IsBlinkOffPhase ? 0.25 : 0.98;
                }
                else if (fallbackDot is not null)
                {
                    fallbackDot.Opacity = item.IsBlinkOffPhase ? 0.25 : 0.75;
                }
            }
        }
        else
        {
            InlineTrayPanel.Children.Clear();
            _inlineTrayVisuals.Clear();
            var inlineTiles = new List<(TrayDisplayItem Item, Border Tile)>(barRecs.Count);
            foreach (var rec in barRecs)
            {
                var item = bitmapByKey[rec.Key];
                var (tile, img, dot) = BuildInlineTrayTile(item);
                InlineTrayPanel.Children.Add(tile);
                _inlineTrayVisuals.Add((rec.Key, tile, img, dot));
                inlineTiles.Add((item, tile));
            }

            if (_monitor.IsPrimary && inlineTiles.Count > 0)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                {
                    foreach (var (item, tile) in inlineTiles)
                    {
                        if (!tile.IsLoaded || tile.ActualWidth < 2) continue;
                        try
                        {
                            var tl = tile.PointToScreen(new Point(0, 0));
                            var br = tile.PointToScreen(new Point(tile.ActualWidth, tile.ActualHeight));
                            _trayProxyHost.UpdateIconScreenRect(item.Record.Key, new ScreenRect(
                                (int)Math.Round(tl.X),
                                (int)Math.Round(tl.Y),
                                (int)Math.Round(br.X),
                                (int)Math.Round(br.Y)));
                        }
                        catch { }
                    }
                });
            }
        }

        // Lazy overflow popup population: only rebuild overflow visual tree while the popup is actually open!
        _pendingOverflowItems = overflowRecs.Select(r => bitmapByKey[r.Key]).ToList();
        _overflowDirty = true;
        if (_trayOverflowPopup.IsOpen)
        {
            _trayOverflowPopup.Populate(_pendingOverflowItems);
            _trayOverflowPopup.UpdateNativePeekLabel(_taskbarController.IsTrayPeekActive);
            _overflowDirty = false;
        }

        TrayOverflowButton.ToolTip = _pendingOverflowItems.Count > 0
            ? $"已收纳 {_pendingOverflowItems.Count} 个托盘图标（点击展开）"
            : "系统托盘与原生任务栏选项";
    }

    private System.Windows.Media.Imaging.BitmapSource ConvertInlineTrayBitmap(TrayDisplayItem item)
    {
        System.Windows.Media.Imaging.BitmapSource? hiRes = null;
        if (item.IconBitmap!.PixelWidth <= 24)
        {
            string? exePath = TrayProxyHost.TryResolveOwnerExePath(item.Record.Key.OwnerHwnd);
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                hiRes = SharedIconCache.GetOrExtract(exePath, 96);
            }
        }
        return MenuBarMonochromeIconConverter.Convert(item.IconBitmap, _useDarkTopBarInk, hiRes);
    }

    private (Border Tile, Image? IconImg, Ellipse? FallbackDot) BuildInlineTrayTile(TrayDisplayItem item)
    {
        UIElement iconEl;
        Image? iconImg = null;
        Ellipse? fallbackDot = null;
        if (item.IconBitmap is not null)
        {
            var monoBmp = ConvertInlineTrayBitmap(item);
            iconImg = new Image
            {
                Source = monoBmp,
                Width = 14,
                Height = 14,
                Stretch = Stretch.Uniform,
                Opacity = item.IsBlinkOffPhase ? 0.25 : 0.98,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(iconImg, BitmapScalingMode.HighQuality);
            iconEl = iconImg;
        }
        else
        {
            fallbackDot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Opacity = item.IsBlinkOffPhase ? 0.25 : 0.75,
                Fill = Resources["MenuBarForegroundBrush"] as Brush ?? Brushes.White
            };
            iconEl = fallbackDot;
        }

        var tile = new Border
        {
            Width = 24,
            Height = 22,
            Margin = new Thickness(1, 0, 1, 0),
            CornerRadius = new CornerRadius(5),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Tag = item,
            ToolTip = string.IsNullOrWhiteSpace(item.Record.Tooltip) ? "托盘应用" : item.Record.Tooltip,
            Child = iconEl
        };

        tile.MouseEnter += (_, _) => tile.Background = Resources["MenuBarHoverBrush"] as Brush ?? Brushes.Transparent;
        tile.MouseLeave += (_, _) => tile.Background = Brushes.Transparent;

        tile.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            var curItem = tile.Tag as TrayDisplayItem ?? item;
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                HandleTrayIconPinToggled(curItem);
                return;
            }

            var (rect, pt) = CaptureTileMetrics(tile);
            var action = e.ClickCount >= 2 ? TrayMouseAction.LeftDoubleClick : TrayMouseAction.LeftClick;
            HandleTrayIconInvoked(curItem, action, rect, pt);
        };

        tile.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var curItem = tile.Tag as TrayDisplayItem ?? item;
            var (rect, pt) = CaptureTileMetrics(tile);
            HandleTrayIconInvoked(curItem, TrayMouseAction.RightClick, rect, pt);
        };

        tile.MouseUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Middle)
            {
                e.Handled = true;
                var curItem = tile.Tag as TrayDisplayItem ?? item;
                var (rect, pt) = CaptureTileMetrics(tile);
                HandleTrayIconInvoked(curItem, TrayMouseAction.MiddleClick, rect, pt);
            }
        };

        return (tile, iconImg, fallbackDot);
    }

    private static (ScreenRect Rect, Point AnchorPoint) CaptureTileMetrics(FrameworkElement tile)
    {
        try
        {
            var tl = tile.PointToScreen(new Point(0, 0));
            var br = tile.PointToScreen(new Point(tile.ActualWidth, tile.ActualHeight));
            var rect = new ScreenRect(
                (int)Math.Round(tl.X),
                (int)Math.Round(tl.Y),
                (int)Math.Round(br.X),
                (int)Math.Round(br.Y));
            return (rect, new Point((tl.X + br.X) * 0.5, br.Y));
        }
        catch
        {
            return (default, new Point(0, 0));
        }
    }

    private void HandleTrayIconInvoked(TrayDisplayItem item, TrayMouseAction action, ScreenRect rectPx, Point anchorPtPx)
    {
        _menuPopup.IsOpen = false;
        _calendarPopup.IsOpen = false;
        if (rectPx.Width > 0 && rectPx.Height > 0)
        {
            _trayProxyHost.UpdateIconScreenRect(item.Record.Key, rectPx);
        }
        _trayProxyHost.DispatchMouseAction(
            item.Record,
            action,
            (int)Math.Round(anchorPtPx.X),
            (int)Math.Round(anchorPtPx.Y));
    }

    private void HandleTrayIconPinToggled(TrayDisplayItem item)
    {
        var currentRecords = _lastTrayItems.Select(i => i.Record).ToList();
        var pinned = _settings.PinnedTrayIconKeys.Count > 0
            ? new List<string>(_settings.PinnedTrayIconKeys)
            : TrayIconRegistry.PartitionForMenuBar(currentRecords, null, defaultInlineCount: 4)
                .BarIcons.Select(r => r.PreferenceKey).ToList();

        string key = item.Record.PreferenceKey;
        int existingIdx = pinned.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)
            || string.Equals(k, item.Record.Key.StablePreferenceId, StringComparison.OrdinalIgnoreCase));
        if (existingIdx >= 0)
        {
            pinned.RemoveAt(existingIdx);
        }
        else
        {
            pinned.Add(key);
        }

        SettingsUpdated?.Invoke(_settings with { PinnedTrayIconKeys = pinned });
    }

    private void HandleTrayOverflowReordered(string sourceKey, string targetKey)
    {
        var records = _lastTrayItems.Select(i => i.Record).ToList();
        var (_, currentOverflow) = TrayIconRegistry.PartitionForMenuBar(
            records,
            _settings.PinnedTrayIconKeys,
            defaultInlineCount: 4,
            overflowOrderKeys: _settings.OverflowTrayOrderKeys);

        var order = currentOverflow.Select(r => r.PreferenceKey).ToList();
        int srcIdx = order.FindIndex(k => string.Equals(k, sourceKey, StringComparison.OrdinalIgnoreCase));
        int dstIdx = order.FindIndex(k => string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase));
        if (srcIdx < 0 || dstIdx < 0 || srcIdx == dstIdx) return;

        string moved = order[srcIdx];
        order.RemoveAt(srcIdx);
        order.Insert(dstIdx, moved);

        SettingsUpdated?.Invoke(_settings with { OverflowTrayOrderKeys = order });
    }

    private void OnTrayOverflowClick(object sender, RoutedEventArgs e)
    {
        _menuPopup.IsOpen = false;
        _calendarPopup.IsOpen = false;
        _controlCenterPopup.IsOpen = false;
        OtherPopupOpening?.Invoke();

        if (_trayOverflowPopup.IsOpen)
        {
            _trayOverflowPopup.IsOpen = false;
            return;
        }

        if (_overflowDirty)
        {
            _trayOverflowPopup.Populate(_pendingOverflowItems);
            _overflowDirty = false;
        }
        _trayOverflowPopup.UpdateNativePeekLabel(_taskbarController.IsTrayPeekActive);
        _trayOverflowPopup.PlacementTarget = TrayOverflowButton;
        _trayOverflowPopup.HorizontalOffset = -92;
        _trayOverflowPopup.VerticalOffset = 4;
        TrayOverflowButton.Tag = "Active";
        _trayOverflowPopup.IsOpen = true;
    }

    private void ToggleNativeTaskbarPeek()
    {
        if (_taskbarController.IsTrayPeekActive)
        {
            _taskbarController.EndTrayPeek();
            _trayProxyHost.ResyncAllTrayIcons();
        }
        else
        {
            _taskbarController.BeginTrayPeek();
        }
        _trayOverflowPopup.UpdateNativePeekLabel(_taskbarController.IsTrayPeekActive);
    }

    private void OnImeClick(object sender, RoutedEventArgs e)
    {
        SystemStatusProvider.ToggleChineseEnglishOrLayout(_vm.ActiveTargetHwnd);
        _vm.InputMethodLabel = _statusProvider.CaptureImeBadgeOnly(_vm.ActiveTargetHwnd);
    }

    private void OnImeRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SystemStatusProvider.SwitchKeyboardLayout(_vm.ActiveTargetHwnd);
        _vm.InputMethodLabel = _statusProvider.CaptureImeBadgeOnly(_vm.ActiveTargetHwnd);
    }

    private void OnSpotlightClick(object sender, RoutedEventArgs e)
    {
        _menuPopup.IsOpen = false;
        _calendarPopup.IsOpen = false;
        _trayOverflowPopup.IsOpen = false;
        _controlCenterPopup.IsOpen = false;
        SpotlightRequested?.Invoke();
    }

    private void OnBatteryClick(object sender, RoutedEventArgs e)
    {
        _menuPopup.IsOpen = false;
        _calendarPopup.IsOpen = false;
        _trayOverflowPopup.IsOpen = false;
        _controlCenterPopup.IsOpen = false;
        OtherPopupOpening?.Invoke();

        if (_batteryPopup.IsOpen)
        {
            _batteryPopup.IsOpen = false;
            return;
        }

        _batteryPopup.PlacementTarget = BatteryButton;
        _batteryPopup.HorizontalOffset = -170;
        _batteryPopup.VerticalOffset = 4;
        BatteryButton.Tag = "Active";
        _batteryPopup.IsOpen = true;
    }

    private void OnWifiBarClick(object sender, RoutedEventArgs e)
    {
        _menuPopup.IsOpen = false;
        _calendarPopup.IsOpen = false;
        _trayOverflowPopup.IsOpen = false;
        OtherPopupOpening?.Invoke();

        if (_controlCenterPopup.IsOpen)
        {
            _controlCenterPopup.IsOpen = false;
            return;
        }

        _controlCenterPopup.SwitchPage(ControlCenterPopup.SubPage.Wifi);
        _controlCenterPopup.PlacementTarget = WifiBarButton;
        _controlCenterPopup.HorizontalOffset = -230;
        _controlCenterPopup.VerticalOffset = 4;
        ControlCenterButton.Tag = "Active";
        _controlCenterPopup.IsOpen = true;
    }

    private void OnControlCenterClick(object sender, RoutedEventArgs e)
    {
        _menuPopup.IsOpen = false;
        _calendarPopup.IsOpen = false;
        _trayOverflowPopup.IsOpen = false;
        OtherPopupOpening?.Invoke();

        if (_controlCenterPopup.IsOpen)
        {
            _controlCenterPopup.IsOpen = false;
            return;
        }

        _controlCenterPopup.SwitchPage(ControlCenterPopup.SubPage.Main);
        _controlCenterPopup.PlacementTarget = ControlCenterButton;
        _controlCenterPopup.HorizontalOffset = -270;
        _controlCenterPopup.VerticalOffset = 4;
        ControlCenterButton.Tag = "Active";
        _controlCenterPopup.IsOpen = true;
        ControlCenterRequested?.Invoke();
    }

    private void OnClockClick(object sender, RoutedEventArgs e)
    {
        _menuPopup.IsOpen = false;
        _trayOverflowPopup.IsOpen = false;
        _controlCenterPopup.IsOpen = false;
        _batteryPopup.IsOpen = false;

        if (NotificationCenterRequested is not null)
        {
            _calendarPopup.IsOpen = false;
            NotificationCenterRequested.Invoke();
            return;
        }

        if (_calendarPopup.IsOpen)
        {
            _calendarPopup.IsOpen = false;
            return;
        }

        _calendarPopup.PlacementTarget = ClockButton;
        _calendarPopup.HorizontalOffset = -170;
        _calendarPopup.VerticalOffset = 4;
        _calendarPopup.IsOpen = true;
    }

    public void ToggleNotificationCalendarFromHotCorner()
    {
        OnClockClick(ClockButton, new RoutedEventArgs());
    }

    private void OnControlCenterMouseWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        int delta = e.Delta > 0 ? 4 : -4;
        _ = System.Threading.Tasks.Task.Run(() => _audioQuickControl.StepVolumePercent(delta));
    }

    private readonly object _volumeZoneGate = new();
    private ScreenRect _cachedVolumeZonePx;

    public bool IsScreenPointInVolumeWheelZone(int xPx, int yPx)
    {
        lock (_volumeZoneGate)
        {
            var r = _cachedVolumeZonePx;
            return r.Width > 0 && xPx >= r.Left && xPx <= r.Right && yPx >= r.Top && yPx <= r.Bottom;
        }
    }

    private void UpdateCachedVolumeWheelZone()
    {
        try
        {
            if (!IsVisible || !ControlCenterButton.IsVisible || ControlCenterButton.ActualWidth < 2) return;
            FrameworkElement leftAnchor = BatteryButton.IsVisible ? BatteryButton : (WifiBarButton.IsVisible ? WifiBarButton : ControlCenterButton);
            Point tl = leftAnchor.PointToScreen(new Point(0, 0));
            Point br = ControlCenterButton.PointToScreen(new Point(ControlCenterButton.ActualWidth, ControlCenterButton.ActualHeight));
            var rect = new ScreenRect(
                (int)Math.Floor(Math.Min(tl.X, br.X)) - 6,
                (int)Math.Floor(Math.Min(tl.Y, br.Y)) - 4,
                (int)Math.Ceiling(Math.Max(tl.X, br.X)) + 6,
                (int)Math.Ceiling(Math.Max(tl.Y, br.Y)) + 4);
            bool changed;
            lock (_volumeZoneGate)
            {
                changed = _cachedVolumeZonePx != rect;
                _cachedVolumeZonePx = rect;
            }
            if (changed) VolumeWheelZoneChanged?.Invoke();
        }
        catch { }
    }

    private static void LaunchUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }

    private static void LaunchProcess(string fileName, string? arguments = null)
    {
        try { Process.Start(new ProcessStartInfo(fileName, arguments ?? string.Empty) { UseShellExecute = true }); } catch { }
    }

    private static void LaunchTerminal(bool asAdmin)
    {
        try
        {
            var psi = new ProcessStartInfo("wt.exe") { UseShellExecute = true };
            if (asAdmin) psi.Verb = "runas";
            Process.Start(psi);
        }
        catch
        {
            try
            {
                var fallback = new ProcessStartInfo("powershell.exe") { UseShellExecute = true };
                if (asAdmin) fallback.Verb = "runas";
                Process.Start(fallback);
            }
            catch { }
        }
    }

    private static void SendWinChord(ushort vk)
    {
        const uint INPUT_KEYBOARD = 1;
        const uint KEYEVENTF_KEYUP = 0x0002;
        const ushort VK_LWIN = 0x5B;

        var inputs = new INPUT[4];
        inputs[0].type = INPUT_KEYBOARD;
        inputs[0].u.ki.wVk = VK_LWIN;
        inputs[1].type = INPUT_KEYBOARD;
        inputs[1].u.ki.wVk = vk;
        inputs[2].type = INPUT_KEYBOARD;
        inputs[2].u.ki.wVk = vk;
        inputs[2].u.ki.dwFlags = KEYEVENTF_KEYUP;
        inputs[3].type = INPUT_KEYBOARD;
        inputs[3].u.ki.wVk = VK_LWIN;
        inputs[3].u.ki.dwFlags = KEYEVENTF_KEYUP;
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk, wScan;
        public uint dwFlags, time;
        public nuint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    protected override void OnClosed(EventArgs e)
    {
        Microsoft.Win32.SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _statusTimer.Stop();
        _imeTimer.Stop();
        if (_monitor.IsPrimary && Hwnd != 0)
        {
            DeregisterShellHookWindow(Hwnd);
        }
        base.OnClosed(e);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterShellHookWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeregisterShellHookWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ExitWindowsEx(uint uFlags, uint dwReason);

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.Bool)] bool hibernate, [MarshalAs(UnmanagedType.Bool)] bool forceCritical, [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);
}
