using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.MenuEngine;
using TahoeDesk.Core.Notifications;
using TahoeDesk.Core.Search;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.SystemControl;
using TahoeDesk.UI.Dock;
using TahoeDesk.UI.Glass;
using TahoeDesk.UI.Island;
using TahoeDesk.UI.Launchpad;
using TahoeDesk.UI.MenuBar;
using TahoeDesk.UI.Notifications;
using TahoeDesk.UI.QuickLook;
using TahoeDesk.UI.Settings;
using TahoeDesk.UI.Shelf;
using TahoeDesk.UI.Shell;
using TahoeDesk.UI.Spotlight;
using TahoeDesk.UI.StageManager;
using TahoeDesk.UI.StandBy;
using TahoeDesk.UI.Switcher;
using TahoeDesk.UI.Tray;
using TahoeDesk.UI.Widgets;
using Microsoft.Win32;

namespace TahoeDesk.UI;

public partial class App : Application
{
    private sealed record DisplayShellPair(MonitorContext Monitor, MenuBarWindow MenuBar, DockWindow Dock);

    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _cleanExitEvent;
    private JsonSettingsStore? _settingsStore;
    private GlassSettings _settings = GlassSettings.Default;
    private TaskbarController? _taskbarController;
    private Win32TaskbarNative? _taskbarNative;
    private WindowTracker? _windowTracker;
    private ForegroundMenuCoordinator? _menuCoordinator;
    private DxgiBackdropSampler? _backdropSampler;
    private TrayProxyHost? _trayProxyHost;
    private LowLevelWinKeyHook? _winKeyHook;
    private GlobalHotkeyManager? _hotkeyManager;
    private WindowsToastWatcher? _toastWatcher;
    private HotCornerService? _hotCornerService;
    private AudioVolumeWatcher? _volumeWatcher;
    private RecycleBinService? _recycleBinService;
    private readonly WindowSnapshotCache<BitmapSource> _snapshotCache = new(16);
    private readonly List<DisplayShellPair> _shells = [];
    private LaunchpadWindow? _launchpadWindow;
    private SpotlightWindow? _spotlightWindow;
    private QuickSettingsWindow? _settingsWindow;
    private NotificationBannerWindow? _notificationBanner;
    private NotificationCenterWindow? _notificationCenter;
    private VolumeHudWindow? _volumeHud;
    private DesktopWidgetsWindow? _desktopWidgets;
    private StageManagerWindow? _stageManager;
    private AppSwitcherWindow? _appSwitcher;
    private readonly MediaSessionService _menuBarMediaControl = new();
    private DynamicIslandWindow? _dynamicIsland;
    private FileShelfWindow? _fileShelf;
    private QuickLookWindow? _quickLook;
    private SnapPreviewOverlayWindow? _snapOverlay;
    private StandByClockWindow? _standByClock;
    private ClipboardWatcher? _clipboardWatcher;
    private readonly ClipboardHistoryStore _clipboardStore = new(maxItems: 50);
    private readonly NotificationHistoryStore _notificationHistory = new(maxItems: 40);
    private readonly AudioControlService _wheelAudioService = new();
    private readonly MenuCommandDispatcher _systemCommandDispatcher = new();
    private readonly NotificationCooldownTracker _notificationCooldown = new(cooldownMs: 8000);
    private readonly HashSet<string> _unreadAlertedApps = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _unreadAlertGate = new();
    private IReadOnlyList<InstalledAppEntry> _cachedApps = [];
    private IReadOnlyList<IndexedFileEntry> _cachedFiles = [];
    private DispatcherTimer? _periodicRefreshTimer;
    private DispatcherTimer? _foregroundReconcileTimer;
    private DispatcherTimer? _indexRefreshTimer;
    private DispatcherTimer? _displayRebuildDebounceTimer;
    private DispatcherTimer? _idleCheckTimer;
    private DispatcherTimer? _multiMonitorDockTimer;
    private DisplayShellPair? _activeDockShell;
    private DisplayShellPair? _dockTransferCandidate;
    private long _dockTransferEnterMs;
    private readonly HashSet<DisplayShellPair> _fullscreenShells = [];
    private nint _lastForegroundHwnd;
    private string _lastForegroundTitle = string.Empty;
    private readonly LinkedList<string> _recentApps = new();
    private readonly List<string> _stableRunningOrder = [];
    private readonly object _dockStateGate = new();
    private readonly DockSafeZoomManager _dockSafeZoomManager = new();
    private DispatcherTimer? _dockDebounceTimer;
    private int _dockRefreshInFlight;
    private int _visEvalInFlight;
    private int? _originalTaskbarAutoHideState;
    private long _lastAppBarHealMs;
    private long _lastTopmostPulseMs;
    private bool _startupMemoryTrimmed;
    private bool _cleanedUp;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UiTypography.InitializeApplicationTypography(this);

        if (e.Args.Any(a => string.Equals(a, "--restore-taskbar", StringComparison.OrdinalIgnoreCase)))
        {
            Win32TaskbarNative.RestorePrimaryTaskbarNow(restoreState: 0);
            Shutdown(0);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "Local\\TahoeDesk_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            Shutdown(0);
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            LogCrash("AppDomain", args.ExceptionObject as Exception);
            CleanupSafe();
        };
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash("Dispatcher", args.Exception);
            // Recover gracefully from WPF D3D9 render-thread reset (0x88980406) during external monitor hot-unplug!
            if (args.Exception is System.Runtime.InteropServices.COMException comEx
                && unchecked((uint)comEx.HResult) == 0x88980406u)
            {
                args.Handled = true;
                LiquidGlassSurface.BroadcastDeviceReset();
                ScheduleDisplayRebuild();
                return;
            }
            CleanupSafe();
            args.Handled = false;
        };
        SystemEvents.SessionEnding += OnSessionEnding;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.UserPreferenceChanged += OnAppUserPreferenceChanged;

        // Enable taskbar auto-hide BEFORE acquiring work area so Windows releases the bottom ~48px reserved strip
        // on EVERY monitor (primary + external), allowing maximized windows to truly fill the full screen!
        // Always restore auto-hide OFF (0) on exit/crash so the native Windows taskbar reappears cleanly.
        int origState = Win32TaskbarNative.GetTaskbarAutoHideState();
        int restoredState = origState & ~Win32TaskbarNative.ABS_AUTOHIDE;
        _originalTaskbarAutoHideState = restoredState;
        if ((origState & Win32TaskbarNative.ABS_AUTOHIDE) == 0)
        {
            Win32TaskbarNative.SetTaskbarAutoHideState(origState | Win32TaskbarNative.ABS_AUTOHIDE);
        }

        LaunchWatchdog(restoredState);

        _settingsStore = new JsonSettingsStore();
        bool firstRun = !File.Exists(_settingsStore.FilePath);
        _settings = _settingsStore.Load();
        if (firstRun)
        {
            _settings = SeedDefaultPins(_settings);
            _settingsStore.Save(_settings);
        }
        else if (_settings.SettingsSchemaVersion < 3)
        {
            // One-time v3 defaults migration: hide Dock on maximized/fullscreen (NOT floating overlap), hide redundant MenuBar Wi-Fi
            _settings = _settings with
            {
                SettingsSchemaVersion = 3,
                DockAutoHide = DockAutoHideMode.Smart,
                ShowMenuBarWifiIcon = false,
                ShowMinimizedWindowsInDock = false
            };
            _settingsStore.Save(_settings);
        }

        // One-time auto-import of native Windows Taskbar pinned apps for existing users upgrading to v1.2+
        if (!_settings.HasImportedTaskbarPins)
        {
            var importedPins = TaskbarPinnedAppsImporter.ImportFromWindowsTaskbar();
            var mergedPins = TaskbarPinnedAppsImporter.MergePinnedApps(_settings.PinnedAppPaths, importedPins, out _);
            _settings = _settings with
            {
                PinnedAppPaths = mergedPins,
                HasImportedTaskbarPins = true
            };
            _settingsStore.Save(_settings);
        }

        EnsureNativeMinimizeAnimationEnabled();

        var monitors = MonitorContext.GetAllMonitors();
        bool isDark = ResolveIsDarkMode(_settings);
        WindowInteropHelperEx.SetUnifiedShellCardOpacity(_settings.WindowOpacity);
        LiquidGlassSurface.ConfigureGlobalOverlayOpacity(_settings.WindowOpacity);
        LiquidGlassSurface.ConfigureGlobalTint(_settings.GlassTint, WallpaperLuminanceSampler.GetWallpaperAccentColor());
        LiquidGlassSurface.ConfigureGlobalRemoteDesktopSafe(_settings.RemoteDesktopSafeGlass);

        _taskbarNative = new Win32TaskbarNative();
        _taskbarController = new TaskbarController(_taskbarNative);
        _windowTracker = new WindowTracker();
        _recycleBinService = new RecycleBinService();
        _backdropSampler = new DxgiBackdropSampler();
        _trayProxyHost = new TrayProxyHost();
        _winKeyHook = new LowLevelWinKeyHook { Enabled = _settings.InterceptWinKeyForLaunchpad };
        _hotkeyManager = new GlobalHotkeyManager();

        // Lazy-initialize LaunchpadWindow & SpotlightWindow on first open so idle startup stays lean!
        _clipboardWatcher = new ClipboardWatcher(_clipboardStore) { Enabled = _settings.EnableClipboardHistory };
        _clipboardWatcher.Start();

        var extractors = new IMenuExtractor[]
        {
            new Win32GetMenuExtractor(),
            new StaticUiaMenuExtractor()
        };
        _menuCoordinator = new ForegroundMenuCoordinator(
            extractors,
            JsonProfileMenuProvider.CreateBuiltIn(),
            (uint)Environment.ProcessId);

        foreach (var monitor in monitors)
        {
            var menuBar = new MenuBarWindow(monitor, _taskbarController, _windowTracker, _backdropSampler, _trayProxyHost, _settings, isDark, _hotkeyManager);
            var dock = new DockWindow(monitor, _backdropSampler, _settings, isDark, _snapshotCache);

            menuBar.SettingsRequested += OpenQuickSettings;
            menuBar.SettingsUpdated += ApplyUpdatedSettings;
            menuBar.RestoreNativeTaskbarRequested += () =>
            {
                CleanupSafe();
                Shutdown(0);
            };
            menuBar.SpotlightRequested += () => ToggleSpotlight(monitor);
            menuBar.NotificationCenterRequested += () => ToggleNotificationCenter(monitor);
            menuBar.VolumeWheelZoneChanged += PushVolumeZonesToHook;
            menuBar.OtherPopupOpening += () => _notificationCenter?.DismissAnimated();
            menuBar.WindowFlashDetected += HandleWindowFlashDetected;
            menuBar.WeatherSnapshotUpdated += BroadcastWeatherSnapshot;
            menuBar.NowPlayingToggleRequested += () => _ = _menuBarMediaControl.TogglePlayPauseAsync();

            dock.WindowListProvider = () => _windowTracker?.GetTopLevelWindows() ?? [];
            dock.LaunchpadRequested += () => ToggleLaunchpad(monitor);
            dock.SettingsUpdated += ApplyUpdatedSettings;
            dock.RemoveRecentAppRequested += RemoveRecentApp;
            dock.ActivateTrayAppRequested += HandleActivateTrayApp;
            dock.RecycleBinChanged += () =>
            {
                _recycleBinService?.InvalidateCache();
                RefreshDockItems();
            };

            menuBar.Show();
            dock.Show();

            _shells.Add(new DisplayShellPair(monitor, menuBar, dock));
        }

        InitializeActiveDockMonitor();

        _menuCoordinator.SnapshotChanged += snap =>
        {
            foreach (var s in _shells) s.MenuBar.UpdateMenuSnapshot(snap);
        };

        _taskbarController.BarsVisibilityChanged += visible => Dispatcher.InvokeAsync(() =>
        {
            var vis = visible ? Visibility.Visible : Visibility.Collapsed;
            foreach (var s in _shells)
            {
                s.MenuBar.Visibility = vis;
                s.Dock.Visibility = (visible && s == _activeDockShell) ? Visibility.Visible : Visibility.Collapsed;
            }
        });
        _taskbarController.DockYieldForTrayChanged += yield => Dispatcher.InvokeAsync(() =>
        {
            foreach (var s in _shells) s.Dock.SetYieldForTray(yield);
        });

        _windowTracker.TaskbarShownDetected += () => _taskbarController.HandleTaskbarShownEvent();
        _windowTracker.ForegroundChanged += OnForegroundChanged;
        _windowTracker.WindowMinimizing += OnWindowMinimizing;
        _windowTracker.WindowsChanged += ScheduleDockRefresh;

        // Acquire taskbar suppression + optional top AppBar (skipped when AutoHideMenuBarOnMaximized is enabled)
        var primary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];
        bool reserveTopBar = !_settings.AutoHideMenuBarOnMaximized;
        _taskbarController.Acquire(primary.MenuBar.Hwnd, primary.Monitor, topBarDip: (int)Math.Round(primary.MenuBar.Height), reserveTopAppBar: reserveTopBar);
        if (reserveTopBar)
        {
            foreach (var s in _shells)
            {
                if (s != primary)
                {
                    int secHeightPx = (int)Math.Round(s.MenuBar.Height * s.Monitor.DpiScale);
                    _taskbarNative.RegisterTopAppBar(s.MenuBar.Hwnd, secHeightPx, s.Monitor.Bounds);
                }
            }
        }
        // Re-hide primary & secondary native taskbars after secondary AppBar registrations
        _taskbarController.HandleTaskbarShownEvent();

        // Register global Spotlight hotkey (Alt+Space) & Clipboard History (Alt+V) on primary MenuBar HWND
        _hotkeyManager.Register(primary.MenuBar.Hwnd, id: 1, _settings.SpotlightHotkey, () => ToggleSpotlight(GetCursorMonitor()));
        _hotkeyManager.Register(primary.MenuBar.Hwnd, id: 2, "Alt+V", () =>
        {
            if (_settings.EnableClipboardHistory)
            {
                ToggleSpotlight(GetCursorMonitor(), SpotlightFilterMode.Clipboard);
            }
        });
        _winKeyHook.WinDigitShortcutsEnabled = _settings.EnableWinNumberDockHotkeys;
        _winKeyHook.MacAppSwitcherEnabled = _settings.EnableMacAppSwitcher;
        _winKeyHook.WindowTilingEnabled = _settings.EnableWindowTiling;
        _winKeyHook.QuickLookEnabled = _settings.EnableQuickLook;
        _winKeyHook.FileShelfShakeEnabled = _settings.EnableFileShelf;
        _winKeyHook.IsQuickLookVisibleCheck = () => _quickLook is { IsVisible: true };
        _winKeyHook.SingleWinPressed += () => Dispatcher.InvokeAsync(() => ToggleLaunchpad(GetCursorMonitor()));
        _winKeyHook.WinDigitPressed += idx => Dispatcher.InvokeAsync(() => HandleWinDigitDockHotkey(idx));
        _winKeyHook.WindowTileRequested += preset => Dispatcher.InvokeAsync(() => HandleWindowTileRequested(preset));
        _winKeyHook.QuickLookRequested += (fgHwnd, isDesktop) => Dispatcher.InvokeAsync(() => HandleQuickLookRequested(fgHwnd, isDesktop));
        _winKeyHook.DragShakeDetected += (sx, sy) => Dispatcher.InvokeAsync(() => HandleDragShakeDetected(sx, sy));
        _winKeyHook.AltTabStepRequested += rev => Dispatcher.InvokeAsync(() => HandleAltTabStep(rev));
        _winKeyHook.AltTabCommitted += () => Dispatcher.InvokeAsync(() => _appSwitcher?.CommitSelection());
        _winKeyHook.AltTabCancelled += () => Dispatcher.InvokeAsync(() => _appSwitcher?.CancelSwitcher());
        _winKeyHook.AltTabQuickAction += key => Dispatcher.InvokeAsync(() => _appSwitcher?.HandleQuickKey(key));
        _winKeyHook.IsPointInMenuBarVolumeZone = (x, y) => _shells.Any(s => s.MenuBar.IsScreenPointInVolumeWheelZone(x, y));
        _winKeyHook.ImeSwitchKeyObserved += ScheduleDebouncedImeRefresh;
        _winKeyHook.MenuBarVolumeWheelStepped += step => _ = Task.Run(() =>
        {
            var st = _wheelAudioService.StepVolumePercent(step);
            if (st.IsAvailable)
            {
                HandleSystemVolumeChanged(st.VolumePercent, st.IsMuted, Guid.Empty);
            }
        });
        _winKeyHook.TitleBarDoubleClicked += hwnd => Dispatcher.InvokeAsync(() => HandleTitleBarDoubleClicked(hwnd));
        _winKeyHook.TitleBarClientDoubleClicked += (hwnd, preRect) => _ = HandleTitleBarClientDoubleClickedAsync(hwnd, preRect);
        _winKeyHook.Start();

        // Sync optional Phase 2/3 modules (Desktop Widgets & Stage Manager: 0 bytes RAM when disabled!)
        SyncOptionalModules();

        // macOS Hot Corners (0% CPU when all 4 corners are None)
        _hotCornerService = new HotCornerService
        {
            IsFullscreenProvider = () => _winKeyHook is { IsFullscreenActive: true }
        };
        _hotCornerService.CornerTriggered += action => Dispatcher.InvokeAsync(() => HandleHotCornerTriggered(action));
        SyncHotCornerConfig();

        // Event-driven CoreAudio volume watcher for macOS Liquid Glass Volume HUD (0% idle CPU)
        _volumeWatcher = new AudioVolumeWatcher();
        _volumeWatcher.VolumeChanged += HandleSystemVolumeChanged;
        _volumeWatcher.Start();

        _windowTracker.Start();

        // Start zero-injection Shell_TrayWnd tray proxy AFTER AppBar registration so SHAppBarMessage hits Explorer cleanly
        _trayProxyHost.IconsChanged += items => Dispatcher.InvokeAsync(() =>
        {
            foreach (var s in _shells) s.MenuBar.UpdateTrayItems(items);
        });
        _trayProxyHost.TrayIconFlashingDetected += pid => _windowTracker.MarkProcessFlashing(pid);
        _trayProxyHost.TrayMessageAlertDetected += HandleTrayMessageAlert;
        _trayProxyHost.Start();

        // Mirror Windows 11 Toast notifications (Antigravity, Codex task finished / approval prompts, etc.)
        _toastWatcher = new WindowsToastWatcher();
        _toastWatcher.ToastReceived += HandleWindowsToastReceived;
        _toastWatcher.Start();
        _ = Task.Run(() =>
        {
            foreach (var (payload, ts) in _toastWatcher.ReadRecentNotifications(12).Reverse())
            {
                _notificationHistory.Add(payload.AppName, payload.Body, null, 0, payload.PrimaryId, ts);
            }
        });

        _dockDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _dockDebounceTimer.Tick += (_, _) =>
        {
            _dockDebounceTimer.Stop();
            _ = RefreshDockItemsAsync();
        };

        _ = RefreshDockItemsAsync();
        OnForegroundChanged(_windowTracker.GetForegroundWindowInfo());
        _ = RefreshSearchAndLaunchpadIndexAsync();

        _periodicRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _periodicRefreshTimer.Tick += (_, _) => _ = RefreshDockItemsAsync();
        _periodicRefreshTimer.Start();

        _foregroundReconcileTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _foregroundReconcileTimer.Tick += (_, _) => ReconcileForegroundAndMonitorVisibility();
        _foregroundReconcileTimer.Start();

        _displayRebuildDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(850) };
        _displayRebuildDebounceTimer.Tick += (_, _) =>
        {
            _displayRebuildDebounceTimer.Stop();
            RebuildShellsForCurrentMonitors();
        };

        _indexRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(10) };
        _indexRefreshTimer.Tick += (_, _) => _ = RefreshSearchAndLaunchpadIndexAsync();
        _indexRefreshTimer.Start();
    }

    private void OnSessionEnding(object? sender, SessionEndingEventArgs e) => CleanupSafe();

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => ScheduleDisplayRebuild();

    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock
            or SessionSwitchReason.RemoteConnect
            or SessionSwitchReason.RemoteDisconnect
            or SessionSwitchReason.ConsoleConnect
            or SessionSwitchReason.ConsoleDisconnect)
        {
            ScheduleDisplayRebuild();
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            ScheduleDisplayRebuild();
        }
    }

    private void OnAppUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General)
        {
            _backdropSampler?.InvalidateWallpaper();
            WallpaperLuminanceSampler.InvalidateCache();
        }
    }

    private void ScheduleDisplayRebuild()
    {
        if (_cleanedUp) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_cleanedUp || _displayRebuildDebounceTimer is null) return;
            _displayRebuildDebounceTimer.Stop();
            _displayRebuildDebounceTimer.Start();
        });
    }

    private void RebuildShellsForCurrentMonitors()
    {
        if (_cleanedUp || _taskbarController is null || _taskbarNative is null || _windowTracker is null
            || _backdropSampler is null || _trayProxyHost is null || _hotkeyManager is null)
        {
            return;
        }

        try
        {
            // 1. Detach ALL D3DImage backbuffers synchronously BEFORE closing windows or resetting D3D9/D3D11
            //    so external-monitor hot-unplug NEVER triggers UCEERR_RENDERTHREADFAILURE (0x88980406)!
            LiquidGlassSurface.BroadcastDeviceReset();

            var oldPrimary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells.FirstOrDefault();
            if (oldPrimary is not null)
            {
                _hotkeyManager.UnregisterAll();
            }

            // 2. Close & recreate optional monitor-bound overlays (Widgets, Stage Manager, Dynamic Island, etc.)
            //    so they migrate cleanly onto the laptop's built-in screen with exact fresh DPI & bounds!
            try { _desktopWidgets?.Close(); } catch { }
            _desktopWidgets = null;
            if (_stageManager is not null)
            {
                _stageManager.RestoreParkedOnClose = false;
                try { _stageManager.Close(); } catch { }
                _stageManager = null;
            }
            try { _dynamicIsland?.StopAndDispose(); _dynamicIsland?.Close(); } catch { }
            _dynamicIsland = null;
            try { _notificationCenter?.Close(); } catch { }
            _notificationCenter = null;
            try { _notificationBanner?.Close(); } catch { }
            _notificationBanner = null;
            try { _spotlightWindow?.Close(); } catch { }
            _spotlightWindow = null;
            try { _fileShelf?.Close(); } catch { }
            _fileShelf = null;
            try { _quickLook?.Close(); } catch { }
            _quickLook = null;
            try { _snapOverlay?.Close(); } catch { }
            _snapOverlay = null;
            try { _appSwitcher?.Close(); } catch { }
            _appSwitcher = null;

            foreach (var s in _shells)
            {
                _taskbarNative.UnregisterAppBar(s.MenuBar.Hwnd);
                try { s.MenuBar.Close(); } catch { }
                try { s.Dock.Close(); } catch { }
            }
            _shells.Clear();

            // 3. Re-initialize D3D11 + D3D9Ex on the currently active GPU adapter & refresh wallpaper cache
            WallpaperLuminanceSampler.InvalidateCache();
            _backdropSampler.RefreshOutputs(recreateDevices: true);

            var monitors = MonitorContext.GetAllMonitors();
            if (monitors.Count == 0)
            {
                // Transient 0-monitor moment during HDMI/DisplayPort switch — retry automatically!
                ScheduleDisplayRebuild();
                return;
            }

            bool isDark = ResolveIsDarkMode(_settings);

            foreach (var monitor in monitors)
            {
                var menuBar = new MenuBarWindow(monitor, _taskbarController, _windowTracker, _backdropSampler, _trayProxyHost, _settings, isDark, _hotkeyManager);
                var dock = new DockWindow(monitor, _backdropSampler, _settings, isDark, _snapshotCache);

                menuBar.SettingsRequested += OpenQuickSettings;
                menuBar.SettingsUpdated += ApplyUpdatedSettings;
                menuBar.RestoreNativeTaskbarRequested += () =>
                {
                    CleanupSafe();
                    Shutdown(0);
                };
                menuBar.SpotlightRequested += () => ToggleSpotlight(monitor);
                menuBar.NotificationCenterRequested += () => ToggleNotificationCenter(monitor);
                menuBar.OtherPopupOpening += () => _notificationCenter?.DismissAnimated();
                menuBar.WindowFlashDetected += HandleWindowFlashDetected;
                menuBar.WeatherSnapshotUpdated += BroadcastWeatherSnapshot;
                menuBar.NowPlayingToggleRequested += () => _ = _menuBarMediaControl.TogglePlayPauseAsync();

                dock.WindowListProvider = () => _windowTracker?.GetTopLevelWindows() ?? [];
                dock.LaunchpadRequested += () => ToggleLaunchpad(monitor);
                dock.SettingsUpdated += ApplyUpdatedSettings;
                dock.RemoveRecentAppRequested += RemoveRecentApp;
                dock.ActivateTrayAppRequested += HandleActivateTrayApp;
                dock.RecycleBinChanged += () =>
                {
                    _recycleBinService?.InvalidateCache();
                    RefreshDockItems();
                };

                menuBar.Show();
                dock.Show();

                _shells.Add(new DisplayShellPair(monitor, menuBar, dock));
            }

            InitializeActiveDockMonitor();

            var newPrimary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];
            bool reserveTopBar = !_settings.AutoHideMenuBarOnMaximized;
            _taskbarController.Acquire(newPrimary.MenuBar.Hwnd, newPrimary.Monitor, topBarDip: (int)Math.Round(newPrimary.MenuBar.Height), reserveTopAppBar: reserveTopBar);
            if (reserveTopBar)
            {
                foreach (var s in _shells)
                {
                    if (s != newPrimary)
                    {
                        int secHeightPx = (int)Math.Round(s.MenuBar.Height * s.Monitor.DpiScale);
                        _taskbarNative.RegisterTopAppBar(s.MenuBar.Hwnd, secHeightPx, s.Monitor.Bounds);
                    }
                }
            }

            _hotkeyManager.Register(newPrimary.MenuBar.Hwnd, id: 1, _settings.SpotlightHotkey, () => ToggleSpotlight(GetCursorMonitor()));

            _trayProxyHost.ResyncAllTrayIcons();
            var trayItems = _trayProxyHost.GetCurrentItems();
            foreach (var s in _shells) s.MenuBar.UpdateTrayItems(trayItems);
            SyncHotCornerConfig();
            SyncOptionalModules();
            _ = RefreshDockItemsAsync();
            OnForegroundChanged(_windowTracker.GetForegroundWindowInfo());
        }
        catch (Exception ex)
        {
            LogCrash("DisplayRebuild", ex);
        }
    }

    /// <summary>
    /// Enforces native macOS single-Dock behavior across multi-monitor setups:
    /// only ONE Dock is shown at any time (defaulting to the primary display), and dwelling briefly
    /// at the bottom edge of another display seamlessly transfers the Dock to that display while
    /// hiding the previous display's Dock.
    /// </summary>
    private void InitializeActiveDockMonitor()
    {
        _activeDockShell = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells.FirstOrDefault();
        _dockTransferCandidate = null;
        _dockTransferEnterMs = 0;

        foreach (var s in _shells)
        {
            s.Dock.SetActiveMonitorDock(s == _activeDockShell);
        }

        if (_shells.Count > 1)
        {
            if (_multiMonitorDockTimer is null)
            {
                _multiMonitorDockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
                _multiMonitorDockTimer.Tick += (_, _) => PollMultiMonitorDockTransfer();
            }
            if (!_multiMonitorDockTimer.IsEnabled)
            {
                _multiMonitorDockTimer.Start();
            }
        }
        else
        {
            _multiMonitorDockTimer?.Stop();
        }
    }

    private void PollMultiMonitorDockTransfer()
    {
        if (_cleanedUp || _shells.Count <= 1) return;
        if (!GetCursorPos(out var pt)) return;

        DisplayShellPair? targetShell = null;
        foreach (var s in _shells)
        {
            var b = s.Monitor.Bounds;
            if (pt.X >= b.Left && pt.X < b.Right && pt.Y >= b.Top && pt.Y <= b.Bottom)
            {
                targetShell = s;
                break;
            }
        }

        if (targetShell is null || targetShell == _activeDockShell || _fullscreenShells.Contains(targetShell))
        {
            _dockTransferCandidate = null;
            _dockTransferEnterMs = 0;
            return;
        }

        bool atBottomEdge = pt.Y >= targetShell.Monitor.Bounds.Bottom - 5;
        if (!atBottomEdge)
        {
            _dockTransferCandidate = null;
            _dockTransferEnterMs = 0;
            return;
        }

        long now = Environment.TickCount64;
        if (_dockTransferCandidate != targetShell)
        {
            _dockTransferCandidate = targetShell;
            _dockTransferEnterMs = now;
            return;
        }

        if ((now - _dockTransferEnterMs) >= 220)
        {
            _activeDockShell?.Dock.SetActiveMonitorDock(false);
            _activeDockShell = targetShell;
            _dockTransferCandidate = null;
            _dockTransferEnterMs = 0;
            targetShell.Dock.SetActiveMonitorDock(true, revealImmediately: true);
        }
    }

    private void ReconcileForegroundAndMonitorVisibility()
    {
        if (_windowTracker is null) return;
        var fg = _windowTracker.GetForegroundWindowInfo();
        if (fg.Hwnd != 0 && fg.ProcessId != (uint)Environment.ProcessId)
        {
            if (fg.Hwnd != _lastForegroundHwnd || !string.Equals(fg.WindowTitle, _lastForegroundTitle, StringComparison.Ordinal))
            {
                OnForegroundChanged(fg);
            }
            else if (_windowTracker.HasFlashingForProcessOrExe(fg.ProcessId))
            {
                // Auto-clear any trailing tray blink that fired right after the user opened/read WeChat or 中建通!
                ClearFlashingForForegroundPid(fg.ProcessId);
            }
        }

        // Self-heal if Windows Explorer unexpectedly re-showed primary or secondary native taskbar!
        if (_taskbarController is { IsAcquired: true, IsTrayPeekActive: false }
            && _taskbarNative is not null
            && _taskbarNative.IsAnyNativeTaskbarVisible())
        {
            _taskbarController.HandleTaskbarShownEvent();
        }

        // Self-heal if remote desktop software (ToDesk/Sunlogin/RustDesk/RDP) or Windows display reset
        // wiped our top 28px AppBar work-area reservation (which otherwise lets maximized windows cover the Menu Bar!)
        SelfHealTopAppBarsIfNeeded();

        EvaluatePerMonitorVisibility(fg, forceTopmostPulse: false);
    }

    private void SelfHealTopAppBarsIfNeeded()
    {
        if (_taskbarController is not { IsAcquired: true } || _taskbarNative is null || _shells.Count == 0) return;
        if (_settings.AutoHideMenuBarOnMaximized) return;

        long nowMs = Environment.TickCount64;
        if (nowMs - _lastAppBarHealMs < 2500) return;
        _lastAppBarHealMs = nowMs;

        var liveMonitors = MonitorContext.GetAllMonitors();
        if (liveMonitors.Count == 0) return;

        bool healedAny = false;
        foreach (var s in _shells)
        {
            var liveMon = liveMonitors.FirstOrDefault(m =>
                Math.Abs(m.Bounds.Left - s.Monitor.Bounds.Left) <= 4
                && Math.Abs(m.Bounds.Top - s.Monitor.Bounds.Top) <= 4);
            if (liveMon is null) continue;

            int expectedTopPx = (int)Math.Round(s.MenuBar.Height * liveMon.DpiScale);
            if (liveMon.WorkArea.Top < liveMon.Bounds.Top + expectedTopPx - 4)
            {
                _taskbarNative.RegisterTopAppBar(s.MenuBar.Hwnd, expectedTopPx, liveMon.Bounds);
                if (s.MenuBar.Visibility == Visibility.Visible && s.MenuBar.Hwnd != 0)
                {
                    SetWindowPos(s.MenuBar.Hwnd, new nint(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);
                }
                healedAny = true;
            }
        }

        if (healedAny)
        {
            _lastAppBarHealMs = nowMs;
            int curAutoHide = Win32TaskbarNative.GetTaskbarAutoHideState();
            if ((curAutoHide & Win32TaskbarNative.ABS_AUTOHIDE) == 0)
            {
                Win32TaskbarNative.SetTaskbarAutoHideState(curAutoHide | Win32TaskbarNative.ABS_AUTOHIDE);
            }
            if (!_taskbarController.IsTrayPeekActive)
            {
                _taskbarController.HandleTaskbarShownEvent();
            }
        }
    }

    private void HandleTitleBarDoubleClicked(nint hwnd)
    {
        if (hwnd == 0 || _shells.Count == 0) return;

        var (targetMon, topBarPx, dockReservePx) = ResolveZoomMetricsForWindow(hwnd);
        _dockSafeZoomManager.ToggleZoom(hwnd, targetMon, topBarPx, dockReservePx);
    }

    private async Task HandleTitleBarClientDoubleClickedAsync(nint hwnd, ScreenRect preClickOuterRect)
    {
        if (hwnd == 0 || _shells.Count == 0) return;

        // Watch briefly for custom-chrome apps (WeChat 4.0 Qt6 Weixin.exe, WeCom/中建通 cscec.exe)
        // that handle titlebar double-click inside HTCLIENT and call SW_MAXIMIZE themselves.
        int[] checkDelaysMs = [30, 50, 75];
        foreach (int delay in checkDelaysMs)
        {
            await Task.Delay(delay);
            if (_cleanedUp) return;

            if (IsZoomed(hwnd))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_shells.Count == 0) return;
                    var (targetMon, topBarPx, dockReservePx) = ResolveZoomMetricsForWindow(hwnd);
                    _dockSafeZoomManager.ApplyPostMaximizeVerticalZoom(hwnd, preClickOuterRect, targetMon, topBarPx, dockReservePx);
                });
                return;
            }
        }
    }

    private (MonitorContext Monitor, int TopBarPx, int DockReservePx) ResolveZoomMetricsForWindow(nint hwnd)
    {
        var liveMonitors = MonitorContext.GetAllMonitors();
        MonitorContext targetMon = liveMonitors.FirstOrDefault(m => m.IsPrimary) ?? _shells[0].Monitor;
        if (GetWindowRect(hwnd, out RECT wrc))
        {
            int cx = (wrc.Left + wrc.Right) / 2;
            int cy = (wrc.Top + wrc.Bottom) / 2;
            var hit = liveMonitors.FirstOrDefault(m =>
                cx >= m.Bounds.Left && cx < m.Bounds.Right && cy >= m.Bounds.Top && cy < m.Bounds.Bottom);
            if (hit is not null) targetMon = hit;
        }

        var shell = _shells.FirstOrDefault(s =>
            Math.Abs(s.Monitor.Bounds.Left - targetMon.Bounds.Left) <= 4
            && Math.Abs(s.Monitor.Bounds.Top - targetMon.Bounds.Top) <= 4) ?? _shells[0];

        int topBarPx = (int)Math.Round(shell.MenuBar.Height * targetMon.DpiScale);
        // Exact top edge of the resting Dock glass capsule (DockIconSize + 18 capsule + 6 bottom margin) -> sits flush like macOS!
        int dockReservePx = (int)Math.Round((_settings.DockIconSize + 24) * targetMon.DpiScale);
        return (targetMon, topBarPx, dockReservePx);
    }

    private void EvaluatePerMonitorVisibility(ForegroundWindowInfo fg, bool forceTopmostPulse = true)
    {
        if (_windowTracker is null || _taskbarNative is null || _shells.Count == 0) return;
        if (Interlocked.CompareExchange(ref _visEvalInFlight, 1, 0) != 0) return;

        var windowTracker = _windowTracker;
        var taskbarNative = _taskbarNative;
        var shellSnapshots = _shells.Select(s => (Shell: s, Monitor: s.Monitor)).ToList();

        _ = Task.Run(() =>
        {
            try
            {
                bool d3dFs = taskbarNative.IsD3DFullscreenActive();
                var visibleWindows = windowTracker.GetVisibleWindowBounds();
                bool anyCaptureOverlay = visibleWindows.Any(w => w.IsCaptureOverlay)
                    || (fg.Hwnd != 0 && (WindowTracker.IsWindowTopmost(fg.Hwnd) || WindowTracker.IsKnownCaptureOverlay(fg.ClassName, fg.ProcessName, isTopmost: true)));

                var results = new List<(DisplayShellPair Shell, bool Fullscreen, bool Maximized, bool IsPrimary)>(shellSnapshots.Count);
                bool primaryFullscreen = false;

                foreach (var (shell, mon) in shellSnapshots)
                {
                    bool monFullscreen = false;
                    bool monMaximized = false;

                    foreach (var w in visibleWindows)
                    {
                        int cx = (w.Bounds.Left + w.Bounds.Right) / 2;
                        int cy = (w.Bounds.Top + w.Bounds.Bottom) / 2;
                        if (cx < mon.Bounds.Left || cx >= mon.Bounds.Right || cy < mon.Bounds.Top || cy >= mon.Bounds.Bottom)
                        {
                            continue;
                        }

                        bool coversMonitor = w.Bounds.Left <= mon.Bounds.Left + 2
                            && w.Bounds.Top <= mon.Bounds.Top + 2
                            && w.Bounds.Right >= mon.Bounds.Right - 2
                            && w.Bounds.Bottom >= mon.Bounds.Bottom - 2;

                        if (coversMonitor && !w.HasCaption && !w.IsCaptureOverlay)
                        {
                            monFullscreen = true;
                        }

                        if (w.IsMaximized)
                        {
                            monMaximized = true;
                        }
                    }

                    if (mon.IsPrimary && d3dFs && fg.Hwnd != 0 && !fg.IsMinimized)
                    {
                        int fcx = (fg.Bounds.Left + fg.Bounds.Right) / 2;
                        int fcy = (fg.Bounds.Top + fg.Bounds.Bottom) / 2;
                        if (fcx >= mon.Bounds.Left && fcx < mon.Bounds.Right && fcy >= mon.Bounds.Top && fcy < mon.Bounds.Bottom)
                        {
                            monFullscreen = true;
                        }
                    }

                    if (mon.IsPrimary) primaryFullscreen = monFullscreen;
                    results.Add((shell, monFullscreen, monMaximized, mon.IsPrimary));
                }

                Dispatcher.InvokeAsync(() =>
                {
                    if (_cleanedUp) return;
                    long nowMs = Environment.TickCount64;
                    bool shouldPulseTopmost = forceTopmostPulse;
                    if (shouldPulseTopmost) _lastTopmostPulseMs = nowMs;

                    _fullscreenShells.Clear();
                    foreach (var (s, monFullscreen, monMaximized, _) in results)
                    {
                        if (monFullscreen) _fullscreenShells.Add(s);
                        var menuVis = monFullscreen ? Visibility.Collapsed : Visibility.Visible;
                        bool isActiveDock = s == _activeDockShell;
                        var dockVis = (!monFullscreen && isActiveDock) ? Visibility.Visible : Visibility.Collapsed;
                        bool visChanged = s.MenuBar.Visibility != menuVis || s.Dock.Visibility != dockVis;
                        if (s.MenuBar.Visibility != menuVis) s.MenuBar.Visibility = menuVis;
                        if (s.Dock.Visibility != dockVis) s.Dock.Visibility = dockVis;
                        s.MenuBar.SetMaximizedOverlap(monMaximized || monFullscreen);
                        s.Dock.SetBottomOverlap(monMaximized || monFullscreen);
                        if (!monFullscreen && !anyCaptureOverlay && (shouldPulseTopmost || visChanged))
                        {
                            s.MenuBar.EnsureTopmost();
                            if (isActiveDock) s.Dock.EnsureTopmost();
                        }
                    }

                    if (shouldPulseTopmost && !anyCaptureOverlay)
                    {
                        _dynamicIsland?.EnsureAboveMenuBar();
                    }

                    if (_winKeyHook is not null)
                    {
                        _winKeyHook.IsFullscreenActive = primaryFullscreen;
                    }
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _visEvalInFlight, 0);
            }
        });
    }

    private void OnForegroundChanged(ForegroundWindowInfo fg)
    {
        if (_shells.Count == 0 || _taskbarController is null || _taskbarNative is null) return;

        uint selfPid = (uint)Environment.ProcessId;
        if (fg.ProcessId == selfPid)
        {
            return;
        }

        // User switched to this app -> clear Dock red dot, tray blink & active notification banner for ALL processes of this app!
        if (fg.ProcessId != 0)
        {
            ClearFlashingForForegroundPid(fg.ProcessId);
        }

        nint prevForeground = _lastForegroundHwnd;
        if (fg.Hwnd != _lastForegroundHwnd)
        {
            foreach (var s in _shells)
            {
                s.MenuBar.DismissPopups();
                s.Dock.DismissPopups();
            }
        }
        _lastForegroundHwnd = fg.Hwnd;
        _lastForegroundTitle = fg.WindowTitle;

        if (_taskbarController is not null && _taskbarNative is not null
            && !_taskbarController.IsTrayPeekActive && _taskbarNative.IsAnyNativeTaskbarVisible())
        {
            _taskbarController.HandleTaskbarShownEvent();
        }

        bool isDesktopFg = string.Equals(fg.ClassName, "WorkerW", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fg.ClassName, "Progman", StringComparison.OrdinalIgnoreCase);

        // On Win+D (Show Desktop), Windows raises WorkerW above normal windows and can demote/minimize overlays.
        // Force an immediate topmost pulse AND a 150ms post-animation re-assert so Dock & MenuBar never disappear!
        EvaluatePerMonitorVisibility(fg, forceTopmostPulse: isDesktopFg);
        if (isDesktopFg)
        {
            _ = Task.Delay(150).ContinueWith(_ => Dispatcher.InvokeAsync(() =>
            {
                if (_cleanedUp) return;
                foreach (var s in _shells)
                {
                    if (s.MenuBar.WindowState == WindowState.Minimized) s.MenuBar.WindowState = WindowState.Normal;
                    if (s.Dock.WindowState == WindowState.Minimized) s.Dock.WindowState = WindowState.Normal;
                    if (s.MenuBar.Visibility == Visibility.Visible) s.MenuBar.EnsureTopmost();
                    if (s.Dock.Visibility == Visibility.Visible) s.Dock.EnsureTopmost();
                }
                _dynamicIsland?.EnsureAboveMenuBar();
            }));
        }
        foreach (var s in _shells)
        {
            s.MenuBar.TriggerImmediateImeRefresh();
            Dispatcher.InvokeAsync(() => s.MenuBar.RefreshAdaptiveInkNow());
        }

        // Raise Desktop Widgets above desktop shell on Win+D (Show Desktop), return to HWND_BOTTOM on any normal app!
        if (_desktopWidgets is not null)
        {
            Dispatcher.InvokeAsync(() => _desktopWidgets?.SetShowDesktopRaised(isDesktopFg));
        }

        if (_stageManager is not null && _windowTracker is not null)
        {
            var stageWins = _windowTracker.GetTopLevelWindows();
            nint fgHwnd = fg.Hwnd;
            Dispatcher.InvokeAsync(() => _stageManager?.UpdateWindows(stageWins, fgHwnd));
        }

        if (_menuCoordinator is not null && fg.Hwnd != 0 && !IsIgnoredMenuBarHelperProcess(fg.ProcessName))
        {
            string displayName = FriendlyAppNameResolver.Resolve(fg.ProcessName, fg.ClassName, fg.WindowTitle);
            _ = _menuCoordinator.OnForegroundChangedAsync(fg.Hwnd, fg.ProcessId, fg.ProcessName, displayName);
        }
    }

    private void ScheduleDockRefresh()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_dockDebounceTimer is null || _cleanedUp) return;
            _dockDebounceTimer.Stop();
            _dockDebounceTimer.Start();
        });
    }

    private void RefreshDockItems() => _ = RefreshDockItemsAsync();

    private async Task RefreshDockItemsAsync()
    {
        if (_windowTracker is null || _recycleBinService is null || _shells.Count == 0 || _cleanedUp) return;
        if (Interlocked.CompareExchange(ref _dockRefreshInFlight, 1, 0) != 0) return;

        var settingsSnapshot = _settings;
        try
        {
            var items = await Task.Run(() =>
            {
                var windows = _windowTracker.GetTopLevelWindows();
                var trayExes = _trayProxyHost?.GetActiveTrayExecutablePaths();
                List<string> recentCopy;
                List<string> stableCopy;

                lock (_dockStateGate)
                {
                    var activeExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var w in windows)
                    {
                        if (string.IsNullOrWhiteSpace(w.ExecutablePath)) continue;
                        activeExes.Add(w.ExecutablePath);

                        if (!_stableRunningOrder.Any(p => string.Equals(p, w.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                        {
                            _stableRunningOrder.Add(w.ExecutablePath);
                        }

                        if (!w.ExecutablePath.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase)
                            && !_recentApps.Any(p => string.Equals(p, w.ExecutablePath, StringComparison.OrdinalIgnoreCase)))
                        {
                            _recentApps.AddFirst(w.ExecutablePath);
                            while (_recentApps.Count > 12) _recentApps.RemoveLast();
                        }
                    }

                    // Keep apps that closed to system tray (e.g. WeChat X button) in _stableRunningOrder so they stay in the Dock!
                    _stableRunningOrder.RemoveAll(p => !activeExes.Contains(p) && (trayExes is null || !trayExes.Contains(p)));
                    recentCopy = _recentApps.ToList();
                    stableCopy = _stableRunningOrder.ToList();
                }

                if (settingsSnapshot.ShowMinimizedWindowsInDock)
                {
                    var minimizedHwnds = new HashSet<nint>(windows.Where(w => w.IsMinimized).Select(w => w.Hwnd));
                    _snapshotCache.Prune(minimizedHwnds);
                }

                var rb = _recycleBinService.Query();
                var built = DockModelCoordinator.BuildDockItems(settingsSnapshot, windows, recentCopy, rb, stableCopy, trayExes);

                // Pre-extract any uncached Dock icons on this background thread so Dock UI thread never blocks on Shell I/O!
                foreach (var item in built)
                {
                    if (item.Kind is DockItemKind.Application or DockItemKind.Folder
                        && !string.IsNullOrWhiteSpace(item.TargetPath)
                        && !SharedIconCache.TryGetCached(item.TargetPath, 96, out _))
                    {
                        nint hwnd = item.OpenWindowHandles.Count > 0 ? item.OpenWindowHandles[0] : 0;
                        SharedIconCache.GetOrExtractForWindow(item.TargetPath, hwnd, 96);
                    }
                }
                return built;
            });

            await Dispatcher.InvokeAsync(() =>
            {
                foreach (var s in _shells) s.Dock.UpdateItems(items);
                if (_stageManager is not null && _windowTracker is not null)
                {
                    _stageManager.UpdateWindows(_windowTracker.GetTopLevelWindows(), _lastForegroundHwnd);
                }
            });
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _dockRefreshInFlight, 0);
        }
    }

    private System.Threading.Timer? _settingsSaveDebounceTimer;
    private volatile GlassSettings? _pendingSettingsToSave;

    private System.Threading.Timer? _imeKeyDebounceTimer;

    private void ScheduleDebouncedImeRefresh()
    {
        if (_cleanedUp) return;
        _imeKeyDebounceTimer ??= new System.Threading.Timer(_ =>
        {
            if (_cleanedUp) return;
            foreach (var s in _shells) s.MenuBar.TriggerImmediateImeRefresh();
        }, null, Timeout.Infinite, Timeout.Infinite);
        _imeKeyDebounceTimer.Change(120, Timeout.Infinite);
    }

    private void PushVolumeZonesToHook()
    {
        if (_winKeyHook is null || _shells.Count == 0) return;
        var zones = new List<ScreenRect>(_shells.Count);
        foreach (var s in _shells)
        {
            var r = s.MenuBar.GetCachedVolumeWheelZone();
            if (r.Width > 0 && r.Height > 0) zones.Add(r);
        }
        _winKeyHook.UpdateMenuBarVolumeZones(zones.ToArray());
    }

    private void ScheduleSettingsSave(GlassSettings settings)
    {
        _pendingSettingsToSave = settings;
        _settingsSaveDebounceTimer ??= new System.Threading.Timer(_ => FlushPendingSettingsSave(), null, Timeout.Infinite, Timeout.Infinite);
        _settingsSaveDebounceTimer.Change(250, Timeout.Infinite);
    }

    private void FlushPendingSettingsSave()
    {
        var toSave = Interlocked.Exchange(ref _pendingSettingsToSave, null);
        if (toSave is not null)
        {
            try { _settingsStore?.Save(toSave); } catch { }
        }
    }

    private void ApplyUpdatedSettings(GlassSettings updated)
    {
        var prev = _settings;
        _settings = updated;
        ScheduleSettingsSave(updated);
        bool isDark = ResolveIsDarkMode(updated);
        if (_winKeyHook is not null)
        {
            _winKeyHook.Enabled = updated.InterceptWinKeyForLaunchpad;
            _winKeyHook.WinDigitShortcutsEnabled = updated.EnableWinNumberDockHotkeys;
            _winKeyHook.MacAppSwitcherEnabled = updated.EnableMacAppSwitcher;
            _winKeyHook.WindowTilingEnabled = updated.EnableWindowTiling;
            _winKeyHook.QuickLookEnabled = updated.EnableQuickLook;
            _winKeyHook.FileShelfShakeEnabled = updated.EnableFileShelf;
        }
        if (_clipboardWatcher is not null)
        {
            _clipboardWatcher.Enabled = updated.EnableClipboardHistory;
        }
        WindowInteropHelperEx.SetUnifiedShellCardOpacity(updated.WindowOpacity);
        LiquidGlassSurface.ConfigureGlobalOverlayOpacity(updated.WindowOpacity);
        LiquidGlassSurface.ConfigureGlobalTint(updated.GlassTint, WallpaperLuminanceSampler.GetWallpaperAccentColor());
        LiquidGlassSurface.ConfigureGlobalRemoteDesktopSafe(updated.RemoteDesktopSafeGlass);
        _settingsWindow?.SyncExternalSettings(updated);
        SyncHotCornerConfig();
        SyncOptionalModules();
        _spotlightWindow?.ApplySettings(updated, isDark);
        _launchpadWindow?.ApplySettings(updated, isDark);
        _quickLook?.ApplySettings(updated, isDark);
        _fileShelf?.ApplySettings(updated, isDark);
        if (_notificationCenter is { IsVisible: true })
        {
            _notificationCenter.RefreshTheme(isDark, updated.OpacityPreset);
        }
        if (prev.AutoHideMenuBarOnMaximized != updated.AutoHideMenuBarOnMaximized && _taskbarController is not null && _taskbarNative is not null && _shells.Count > 0)
        {
            bool reserveTop = !updated.AutoHideMenuBarOnMaximized;
            _taskbarController.SetReserveTopAppBar(reserveTop);
            var primary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];
            foreach (var s in _shells)
            {
                if (s == primary) continue;
                if (reserveTop)
                {
                    int secHeightPx = (int)Math.Round(s.MenuBar.Height * s.Monitor.DpiScale);
                    _taskbarNative.RegisterTopAppBar(s.MenuBar.Hwnd, secHeightPx, s.Monitor.Bounds);
                }
                else
                {
                    _taskbarNative.UnregisterAppBar(s.MenuBar.Hwnd);
                }
            }
            if (!_taskbarController.IsTrayPeekActive)
            {
                _taskbarController.HandleTaskbarShownEvent();
            }
        }
        foreach (var s in _shells)
        {
            s.MenuBar.ApplySettings(updated, isDark);
            s.Dock.ApplySettings(updated, isDark);
        }
        if (!ReferenceEquals(prev.PinnedAppPaths, updated.PinnedAppPaths)
            || !ReferenceEquals(prev.PinnedFolderPaths, updated.PinnedFolderPaths)
            || prev.ShowMinimizedWindowsInDock != updated.ShowMinimizedWindowsInDock
            || prev.ShowRecentApps != updated.ShowRecentApps)
        {
            ScheduleDockRefresh();
        }
    }

    private void ToggleAppPinnedToDock(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return;
        string resolved = InstalledAppScanner.ResolveShortcutTargetOrSelf(targetPath);
        bool exists = _settings.PinnedAppPaths.Any(p =>
            string.Equals(p, targetPath, StringComparison.OrdinalIgnoreCase)
            || string.Equals(p, resolved, StringComparison.OrdinalIgnoreCase));
        var nextPins = exists
            ? _settings.PinnedAppPaths.Where(p =>
                !string.Equals(p, targetPath, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(p, resolved, StringComparison.OrdinalIgnoreCase)).ToList()
            : [.. _settings.PinnedAppPaths, resolved];
        ApplyUpdatedSettings(_settings with { PinnedAppPaths = nextPins });
    }

    private void ClearFlashingForForegroundPid(uint pid)
    {
        if (pid == 0) return;
        string? exePath = TryGetProcessPathById(pid);
        _windowTracker?.ClearProcessFlashing(pid, exePath);
        _trayProxyHost?.ClearFlashingForProcess(pid, exePath);

        string appKey = !string.IsNullOrWhiteSpace(exePath) ? exePath : $"pid:{pid}";
        _notificationCooldown.Reset(appKey);
        lock (_unreadAlertGate)
        {
            _unreadAlertedApps.Remove(appKey);
            _unreadAlertedApps.Remove($"pid:{pid}");
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                string stem = Path.GetFileNameWithoutExtension(exePath);
                if (!string.IsNullOrWhiteSpace(stem))
                {
                    _unreadAlertedApps.Remove($"name:{stem}");
                    string friendly = FriendlyAppNameResolver.Resolve(stem, string.Empty, string.Empty);
                    if (!string.IsNullOrWhiteSpace(friendly)) _unreadAlertedApps.Remove($"name:{friendly}");
                }
            }
        }
        _notificationBanner?.DismissIfAppMatches(appKey);
    }

    private void HandleWindowFlashDetected(nint hwnd)
    {
        // When an app flashes (e.g. WeChat login/notification), Explorer may try to re-show Shell_SecondaryTrayWnd — suppress immediately!
        _taskbarController?.HandleTaskbarShownEvent();
        if (_windowTracker is null || hwnd == 0) return;
        bool newlyFlashing = _windowTracker.MarkWindowFlashing(hwnd);
        if (!newlyFlashing) return;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || _windowTracker.IsForegroundProcessOrExe(pid)) return;

        string? exePath = TryGetProcessPathById(pid);
        string procStem = string.IsNullOrWhiteSpace(exePath) ? string.Empty : Path.GetFileNameWithoutExtension(exePath);
        if (IsIgnoredBackgroundNoiseProcess(procStem)) return;
        string appName = FriendlyAppNameResolver.Resolve(procStem, string.Empty, string.Empty);

        // Try to grab the flashing window's title (helpful for Antigravity / Codex approval or task-finished prompts)
        string? winTitle = null;
        var winMatch = _windowTracker.GetTopLevelWindows().FirstOrDefault(w => w.Hwnd == hwnd);
        if (winMatch is not null && !string.IsNullOrWhiteSpace(winMatch.Title))
        {
            winTitle = winMatch.Title;
            if (!string.IsNullOrWhiteSpace(winMatch.AppDisplayName))
            {
                appName = winMatch.AppDisplayName;
            }
        }

        ShowTopRightMessageNotification(pid, exePath, appName, winTitle, null, hwnd, directBody: null);
    }

    private static readonly HashSet<string> IgnoredBackgroundNoiseProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "ShellExperienceHost",
        "ShellHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "SystemSettings",
        "SndVol",
        "wpscloudsvr",
        "wpscenter",
        "wpsnotify",
        "ksolaunch",
        "OneDrive",
        "SecurityHealthSystray",
        "SecurityHealthHost",
        "RtkAudUService64",
        "igfxTray",
        "igfxEM",
        "nvcontainer",
        "PhoneExperienceHost",
        "GameBar",
        "Widgets",
        "FlClash",
        "FlClashCore",
        "clash-verge",
        "v2rayN",
        "mihomo",
        "steamwebhelper"
    };

    private static readonly HashSet<string> IgnoredMenuBarHelperProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "wpscloudsvr",
        "wpscenter",
        "wpsnotify",
        "ksolaunch",
        "ShellExperienceHost",
        "ShellHost",
        "StartMenuExperienceHost",
        "SearchHost",
        "LockApp"
    };

    private static readonly string[] IgnoredToastKeywords =
    [
        "Windows.SystemToast",
        "Microsoft.Windows.SecHealthUI",
        "Microsoft.SkyDrive",
        "Microsoft.Windows.ShellExperienceHost",
        "wpscloudsvr",
        "WPS云服务",
        "OneDrive",
        "Windows 安全中心",
        "Windows Security",
        "FlClash",
        "Clash"
    ];

    private static bool IsIgnoredBackgroundNoiseProcess(string? procName)
        => !string.IsNullOrWhiteSpace(procName) && IgnoredBackgroundNoiseProcesses.Contains(procName.Trim());

    private static bool IsIgnoredMenuBarHelperProcess(string? procName)
        => !string.IsNullOrWhiteSpace(procName) && IgnoredMenuBarHelperProcesses.Contains(procName.Trim());

    private static bool IsIgnoredToast(WindowsToastPayload toast)
    {
        foreach (var kw in IgnoredToastKeywords)
        {
            if ((!string.IsNullOrWhiteSpace(toast.PrimaryId) && toast.PrimaryId.Contains(kw, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(toast.AppName) && toast.AppName.Contains(kw, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private void HandleTrayMessageAlert(TrayFlashAlert alert)
    {
        if (_windowTracker is null || _cleanedUp) return;
        string procName = string.IsNullOrWhiteSpace(alert.ExePath)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(alert.ExePath);
        if (IsIgnoredBackgroundNoiseProcess(procName))
        {
            return;
        }
        if (_windowTracker.IsForegroundProcessOrExe(alert.OwnerPid, alert.ExePath))
        {
            ClearFlashingForForegroundPid(alert.OwnerPid);
            return;
        }

        ShowTopRightMessageNotification(alert.OwnerPid, alert.ExePath, alert.AppName, alert.Tooltip, alert.Icon, 0, directBody: null);
    }

    private void HandleWindowsToastReceived(WindowsToastPayload toast)
    {
        if (_cleanedUp || _shells.Count == 0) return;
        if (_settings.NotificationDurationSeconds == 0) return;
        if (IsIgnoredToast(toast)) return;

        // Match the toast's AppName (e.g. "Antigravity", "Codex") against open top-level windows or installed apps
        // so we show the crisp real app icon and clicking the banner jumps straight to that window!
        string? exePath = null;
        nint targetHwnd = 0;
        uint matchedPid = 0;

        if (_windowTracker is not null)
        {
            var windows = _windowTracker.GetTopLevelWindows();
            var match = windows.FirstOrDefault(w =>
                w.AppDisplayName.Contains(toast.AppName, StringComparison.OrdinalIgnoreCase)
                || toast.AppName.Contains(w.AppDisplayName, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(w.ExecutablePath).Contains(toast.AppName, StringComparison.OrdinalIgnoreCase)
                || w.Title.Contains(toast.AppName, StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                exePath = match.ExecutablePath;
                targetHwnd = match.Hwnd;
                matchedPid = match.ProcessId;
            }
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            var apps = _cachedApps;
            var installed = apps.FirstOrDefault(a =>
                (!string.IsNullOrWhiteSpace(toast.PrimaryId)
                    && !string.IsNullOrWhiteSpace(a.LaunchTarget)
                    && a.LaunchTarget.Contains(toast.PrimaryId, StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(a.Name)
                    && (a.Name.Contains(toast.AppName, StringComparison.OrdinalIgnoreCase)
                        || toast.AppName.Contains(a.Name, StringComparison.OrdinalIgnoreCase))));
            if (installed is not null)
            {
                exePath = installed.IconPath ?? installed.LaunchTarget;
            }
        }

        ShowTopRightMessageNotification(matchedPid, exePath, toast.AppName, null, null, targetHwnd, directBody: toast.Body);
    }

    private void ShowTopRightMessageNotification(
        uint pid,
        string? exePath,
        string appName,
        string? tooltip,
        BitmapSource? fallbackIcon,
        nint targetHwnd,
        string? directBody = null)
    {
        if (_cleanedUp || _shells.Count == 0) return;

        string displayTitle = string.IsNullOrWhiteSpace(appName) ? "新消息" : appName;
        string subtitle = !string.IsNullOrWhiteSpace(directBody)
            ? directBody
            : NotificationCooldownTracker.FormatMessageSubtitle(displayTitle, tooltip);

        // Always record into Notification Center history drawer (even if floating banners are suppressed or drawer is open)
        _notificationHistory.Add(displayTitle, subtitle, exePath, targetHwnd);

        // If Notification Center drawer is already open, the user is already viewing incoming alerts there — skip redundant floating toast!
        if (_notificationCenter is { IsDrawerOpen: true }) return;

        if (_settings.NotificationDurationSeconds == 0) return;
        if (_winKeyHook is { IsFullscreenActive: true }) return;

        // Notify ONCE per unread app: suppress both repeated blinks of an unread message AND burst floods of
        // multiple messages from the same app until the user switches to / views that app!
        string appKey = !string.IsNullOrWhiteSpace(exePath) ? exePath : (pid != 0 ? $"pid:{pid}" : $"name:{displayTitle}");
        string nameKey = $"name:{displayTitle}";
        lock (_unreadAlertGate)
        {
            if (_unreadAlertedApps.Contains(appKey) || _unreadAlertedApps.Contains(nameKey))
            {
                return;
            }
            _unreadAlertedApps.Add(appKey);
            _unreadAlertedApps.Add(nameKey);
        }

        if (!_notificationCooldown.TryAcquire(appKey, Environment.TickCount64))
        {
            return;
        }

        int durationSec = _settings.NotificationDurationSeconds;

        Dispatcher.InvokeAsync(() =>
        {
            if (_cleanedUp || _shells.Count == 0) return;
            var primary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];

            BitmapSource? icon = !string.IsNullOrWhiteSpace(exePath)
                ? SharedIconCache.GetOrExtract(exePath, 96) ?? fallbackIcon
                : fallbackIcon;

            if (_notificationBanner is null)
            {
                _notificationBanner = new NotificationBannerWindow();
                _notificationBanner.BannerClicked += HandleNotificationBannerClicked;
            }

            _notificationBanner.ShowBanner(
                primary.Monitor,
                primary.MenuBar.Height,
                ResolveIsDarkMode(_settings),
                appKey,
                displayTitle,
                subtitle,
                icon,
                exePath,
                targetHwnd,
                durationSec);
        });
    }

    private void HandleNotificationBannerClicked(string? exePath, nint hwnd)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            lock (_unreadAlertGate)
            {
                _unreadAlertedApps.Remove(exePath);
                string stem = Path.GetFileNameWithoutExtension(exePath);
                if (!string.IsNullOrWhiteSpace(stem)) _unreadAlertedApps.Remove($"name:{stem}");
            }
        }
        if (hwnd != 0 && WindowTracker.ActivateWindow(hwnd))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            // First try activating any existing top-level window of this exe
            if (_windowTracker is not null)
            {
                var win = _windowTracker.GetTopLevelWindows().FirstOrDefault(w =>
                    string.Equals(w.ExecutablePath, exePath, StringComparison.OrdinalIgnoreCase));
                if (win is not null && WindowTracker.ActivateWindow(win.Hwnd))
                {
                    return;
                }
            }

            // Otherwise restore closed-to-tray app (like WeChat / 中建通) directly via its tray icon!
            HandleActivateTrayApp(exePath);
        }
    }

    private static string? TryGetProcessPathById(uint pid)
    {
        if (pid == 0) return null;
        nint hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (hProc == 0) return null;
        try
        {
            var sb = new System.Text.StringBuilder(520);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private void HandleActivateTrayApp(string targetPath)
    {
        if (_trayProxyHost is not null && _trayProxyHost.TryActivateTrayAppByExePath(targetPath))
        {
            return;
        }

        // Fallback if tray icon wasn't captured yet: launch/focus target executable directly
        try
        {
            Process.Start(new ProcessStartInfo(targetPath) { UseShellExecute = true });
        }
        catch { }
    }

    private void RemoveRecentApp(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath)) return;
        lock (_dockStateGate)
        {
            var node = _recentApps.First;
            while (node is not null)
            {
                var next = node.Next;
                if (string.Equals(node.Value, targetPath, StringComparison.OrdinalIgnoreCase))
                {
                    _recentApps.Remove(node);
                }
                node = next;
            }
        }
        RefreshDockItems();
    }

    private void OnWindowMinimizing(nint hwnd)
    {
        if (!_settings.ShowMinimizedWindowsInDock && !_settings.EnableStageManager) return;
        var snap = WindowThumbnailCapturer.CaptureThumbnail(hwnd, targetWidth: 420, targetHeight: 420);
        if (snap is not null)
        {
            _snapshotCache.Put(hwnd, snap);
        }
        if (_stageManager is not null && _windowTracker is not null)
        {
            // Refresh Stage Manager right after Windows finishes setting WS_MINIMIZE so the minimized app
            // (e.g. WeChat) appears in the left perspective strip immediately!
            _ = Task.Delay(120).ContinueWith(_ =>
            {
                if (_cleanedUp || _stageManager is null || _windowTracker is null) return;
                var wins = _windowTracker.GetTopLevelWindows();
                var fg = WindowTracker.GetCurrentForegroundHwnd();
                Dispatcher.InvokeAsync(() => _stageManager?.UpdateWindows(wins, fg));
            }, TaskScheduler.Default);
        }
    }

    private static void EnsureNativeMinimizeAnimationEnabled()
    {
        try
        {
            var info = new ANIMATIONINFO { cbSize = (uint)Marshal.SizeOf<ANIMATIONINFO>() };
            if (SystemParametersInfoW(0x0048 /* SPI_GETANIMATION */, info.cbSize, ref info, 0) && info.iMinAnimate == 0)
            {
                info.iMinAnimate = 1;
                SystemParametersInfoW(0x0049 /* SPI_SETANIMATION */, info.cbSize, ref info, 0x0002 /* SPIF_SENDCHANGE */);
            }
        }
        catch { }
    }

    private async Task RefreshSearchAndLaunchpadIndexAsync()
    {
        try
        {
            var tcs = new TaskCompletionSource<(IReadOnlyList<InstalledAppEntry>, IReadOnlyList<IndexedFileEntry>)>();
            // Dedicated STA thread so COM IShellLinkW resolves every .lnk shortcut reliably
            var thread = new Thread(() =>
            {
                try
                {
                    var apps = InstalledAppScanner.ScanInstalledApps();
                    var files = InstalledAppScanner.ScanLocalUserFiles(maxFiles: 300);
                    tcs.TrySetResult((apps, files));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();

            var (apps, files) = await tcs.Task;

            _cachedApps = apps;
            _cachedFiles = files;

            await Dispatcher.InvokeAsync(() =>
            {
                _spotlightWindow?.UpdateIndex(apps, files);
                _launchpadWindow?.SyncApps(apps);
            });

            if (!_startupMemoryTrimmed)
            {
                _startupMemoryTrimmed = true;
                // Gentle single post-startup non-blocking Gen2 sweep after index scan settles (no K32EmptyWorkingSet page-fault storms!)
                _ = Task.Run(async () =>
                {
                    await Task.Delay(5000).ConfigureAwait(false);
                    if (_cleanedUp) return;
                    TrimWorkingSetNow();
                });
            }
        }
        catch (Exception ex)
        {
            LogCrash("IndexRefresh", ex);
        }
    }

    private static void LogCrash(string source, Exception? ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TahoeDesk");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] {ex}\r\n");
        }
        catch { }
    }

    private LaunchpadWindow? EnsureLaunchpadWindow()
    {
        if (_launchpadWindow is not null) return _launchpadWindow;
        if (_backdropSampler is null) return null;

        bool isDark = ResolveIsDarkMode(_settings);
        _launchpadWindow = new LaunchpadWindow(_backdropSampler);
        _launchpadWindow.ApplySettings(_settings, isDark);
        _launchpadWindow.RescanRequested += () => _ = RefreshSearchAndLaunchpadIndexAsync();
        _launchpadWindow.IsPinnedToDockCheck = path =>
        {
            string resolved = InstalledAppScanner.ResolveShortcutTargetOrSelf(path);
            return _settings.PinnedAppPaths.Any(p =>
                string.Equals(p, path, StringComparison.OrdinalIgnoreCase)
                || string.Equals(p, resolved, StringComparison.OrdinalIgnoreCase));
        };
        _launchpadWindow.PinToDockToggled += ToggleAppPinnedToDock;
        if (_cachedApps.Count > 0) _launchpadWindow.SyncApps(_cachedApps);
        return _launchpadWindow;
    }

    private SpotlightWindow? EnsureSpotlightWindow()
    {
        if (_spotlightWindow is not null) return _spotlightWindow;
        if (_backdropSampler is null) return null;

        bool isDark = ResolveIsDarkMode(_settings);
        _spotlightWindow = new SpotlightWindow(_backdropSampler, _settings, isDark);
        if (_clipboardWatcher is not null)
        {
            _spotlightWindow.AttachClipboard(_clipboardStore, _clipboardWatcher);
        }
        _spotlightWindow.SystemCommandRequested += HandleSpotlightSystemCommand;
        _spotlightWindow.ClipboardPasteRequested += HandleSpotlightClipboardPaste;
        if (_cachedApps.Count > 0 || _cachedFiles.Count > 0)
        {
            _spotlightWindow.UpdateIndex(_cachedApps, _cachedFiles);
        }
        return _spotlightWindow;
    }

    private void ToggleLaunchpad(MonitorContext monitor)
    {
        if (_spotlightWindow is { IsVisible: true }) _spotlightWindow.Hide();
        foreach (var s in _shells)
        {
            s.MenuBar.DismissPopups();
            s.Dock.DismissPopups();
        }
        EnsureLaunchpadWindow()?.ToggleOnMonitor(monitor, _cachedApps);
    }

    private void ToggleSpotlight(MonitorContext monitor, SpotlightFilterMode initialFilter = SpotlightFilterMode.All)
    {
        nint prevFg = WindowTracker.GetCurrentForegroundHwnd();
        if (_launchpadWindow is { IsVisible: true }) _launchpadWindow.DismissSmooth();
        foreach (var s in _shells)
        {
            s.MenuBar.DismissPopups();
            s.Dock.DismissPopups();
        }
        EnsureSpotlightWindow()?.ToggleOnMonitor(monitor, initialFilter, prevFg);
    }

    private void SyncHotCornerConfig()
    {
        if (_hotCornerService is null) return;
        var bounds = _shells.Select(s => s.Monitor.Bounds).ToList();
        _hotCornerService.UpdateConfig(HotCornerConfig.FromSettings(_settings), bounds);
    }

    private void HandleHotCornerTriggered(HotCornerAction action)
    {
        if (_cleanedUp || _shells.Count == 0) return;
        var mon = GetCursorMonitor();
        switch (action)
        {
            case HotCornerAction.MissionControl:
                _systemCommandDispatcher.Dispatch(0, new MenuInvokeAction(MenuActionKind.KeyboardShortcut, Shortcut: "Win+Tab"));
                break;
            case HotCornerAction.ShowDesktop:
                _systemCommandDispatcher.Dispatch(0, new MenuInvokeAction(MenuActionKind.KeyboardShortcut, Shortcut: "Win+D"));
                break;
            case HotCornerAction.Launchpad:
                ToggleLaunchpad(mon);
                break;
            case HotCornerAction.LockScreen:
                HotCornerService.LockScreenNow();
                break;
            case HotCornerAction.NotificationCenter:
                ToggleNotificationCenter(mon);
                break;
            case HotCornerAction.StandByClock:
                ShowStandByClock(mon);
                break;
            case HotCornerAction.FileShelf:
                ToggleFileShelf(mon);
                break;
            case HotCornerAction.ToggleDesktopIcons:
                TogglePureDesktopIcons();
                break;
        }
    }

    private void ToggleNotificationCenter(MonitorContext monitor)
    {
        if (_cleanedUp || _shells.Count == 0) return;
        var shell = _shells.FirstOrDefault(s => s.Monitor.Bounds == monitor.Bounds)
            ?? _shells.FirstOrDefault(s => s.Monitor.IsPrimary)
            ?? _shells[0];

        if (_notificationCenter is null)
        {
            _notificationCenter = new NotificationCenterWindow(_notificationHistory, _backdropSampler);
            _notificationCenter.NotificationClicked += HandleNotificationBannerClicked;
        }
        bool willOpen = !_notificationCenter.IsDrawerOpen;
        if (willOpen && _notificationBanner is { IsVisible: true })
        {
            _notificationBanner.Hide();
        }
        _notificationCenter.ToggleOnMonitor(shell.Monitor, shell.MenuBar.Height, shell.MenuBar.Hwnd, ResolveIsDarkMode(_settings), _settings.OpacityPreset);
    }

    private void BroadcastWeatherSnapshot(WeatherForecastSnapshot snap)
    {
        if (_cleanedUp) return;
        foreach (var s in _shells)
        {
            s.MenuBar.SyncWeatherSnapshot(snap);
        }
    }

    private void SyncOptionalModules()
    {
        if (_cleanedUp || _shells.Count == 0) return;
        var primary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];
        bool isDark = ResolveIsDarkMode(_settings);

        // Desktop Widgets (0 bytes RAM when disabled)
        if (_settings.ShowDesktopWidgets && _backdropSampler is not null)
        {
            if (_desktopWidgets is null)
            {
                _desktopWidgets = new DesktopWidgetsWindow(primary.Monitor, _backdropSampler, _settings, isDark);
                _desktopWidgets.SettingsUpdated += ApplyUpdatedSettings;
                _desktopWidgets.WeatherSnapshotUpdated += BroadcastWeatherSnapshot;
                _desktopWidgets.PomodoroCompleted += () =>
                {
                    _dynamicIsland?.ShowStatusPulse("🍅", "番茄专注时间到", "休息片刻吧");
                };
                _desktopWidgets.Show();
            }
            else
            {
                _desktopWidgets.ApplySettings(primary.Monitor, _settings, isDark);
            }
        }
        else if (_desktopWidgets is not null)
        {
            try { _desktopWidgets.Close(); } catch { }
            _desktopWidgets = null;
            ScheduleMemoryTrim();
        }

        // Top Dynamic Island (0 bytes RAM when disabled)
        if (_settings.EnableDynamicIsland && _backdropSampler is not null)
        {
            if (_dynamicIsland is null)
            {
                _dynamicIsland = new DynamicIslandWindow(primary.Monitor, _backdropSampler, _settings);
                _dynamicIsland.FilesDroppedOnIsland += files =>
                {
                    var shelf = EnsureFileShelf();
                    shelf?.AddExternalFiles(files);
                    shelf?.ToggleOnMonitor(primary.Monitor);
                };
            }
            else
            {
                _dynamicIsland.UpdateMonitor(primary.Monitor);
                _dynamicIsland.ApplySettings(_settings);
            }
        }
        else if (_dynamicIsland is not null)
        {
            try { _dynamicIsland.StopAndDispose(); _dynamicIsland.Close(); } catch { }
            _dynamicIsland = null;
        }

        // StandBy Idle Screen Saver monitor (0% CPU when disabled)
        if (_settings.EnableStandByScreenSaver)
        {
            if (_idleCheckTimer is null)
            {
                _idleCheckTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
                _idleCheckTimer.Tick += (_, _) => CheckStandByIdle();
            }
            if (!_idleCheckTimer.IsEnabled) _idleCheckTimer.Start();
        }
        else
        {
            _idleCheckTimer?.Stop();
        }

        // 3D Perspective Stage Manager (0 bytes RAM when disabled; restores all parked windows when turned off)
        if (_settings.EnableStageManager)
        {
            if (_stageManager is null)
            {
                _stageManager = new StageManagerWindow(primary.Monitor, _snapshotCache, _settings, isDark);
                _stageManager.Show();
                if (_windowTracker is not null)
                {
                    _stageManager.UpdateWindows(_windowTracker.GetTopLevelWindows(), _lastForegroundHwnd);
                }
            }
            else
            {
                _stageManager.ApplySettings(primary.Monitor, _settings, isDark);
            }
        }
        else if (_stageManager is not null)
        {
            try { _stageManager.RestoreAllParkedWindows(); _stageManager.Close(); } catch { }
            _stageManager = null;
            ScheduleMemoryTrim();
        }

        // macOS App Switcher (close & free when disabled)
        if (!_settings.EnableMacAppSwitcher && _appSwitcher is not null)
        {
            try { _appSwitcher.Close(); } catch { }
            _appSwitcher = null;
            ScheduleMemoryTrim();
        }
    }

    private long _lastMemoryTrimMs;

    private void ScheduleMemoryTrim()
    {
        long now = Environment.TickCount64;
        if (now - _lastMemoryTrimMs < 60_000) return;
        _lastMemoryTrimMs = now;
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000).ConfigureAwait(false);
            if (_cleanedUp) return;
            TrimWorkingSetNow();
        });
    }

    private static void TrimWorkingSetNow()
    {
        try
        {
            // Non-blocking background Gen2 collection: reclaims transient startup/index garbage
            // WITHOUT freezing UI/input threads or triggering K32EmptyWorkingSet page-fault storms!
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
        catch { }
    }

    private void HandleAltTabStep(bool reverse)
    {
        if (_cleanedUp || _shells.Count == 0 || !_settings.EnableMacAppSwitcher || _windowTracker is null) return;
        _appSwitcher ??= new AppSwitcherWindow();
        _appSwitcher.StepSwitcher(GetCursorMonitor(), _windowTracker.GetTopLevelWindows(), reverse, ResolveIsDarkMode(_settings));
    }

    private void HandleWinDigitDockHotkey(int zeroBasedIndex)
    {
        if (_cleanedUp || _shells.Count == 0) return;
        var mon = GetCursorMonitor();
        var shell = _shells.FirstOrDefault(s => s.Monitor.Bounds == mon.Bounds)
            ?? _shells.FirstOrDefault(s => s.Monitor.IsPrimary)
            ?? _shells[0];
        shell.Dock.ActivateDockHotkeySlot(zeroBasedIndex);
    }

    private void HandleSystemVolumeChanged(int percent, bool isMuted, Guid context)
    {
        if (_cleanedUp || _shells.Count == 0) return;
        if (!_settings.ShowVolumeHud) return;
        if (context == AudioControlService.InternalControlCenterContext) return;
        if (_winKeyHook is { IsFullscreenActive: true }) return;

        Dispatcher.InvokeAsync(() =>
        {
            if (_cleanedUp || _shells.Count == 0) return;
            var primary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];
            _volumeHud ??= new VolumeHudWindow();
            _volumeHud.ShowVolume(primary.Monitor, percent, isMuted, ResolveIsDarkMode(_settings));
        });
    }

    private MonitorContext GetCursorMonitor()
    {
        if (GetCursorPos(out POINT pt))
        {
            foreach (var s in _shells)
            {
                var b = s.Monitor.Bounds;
                if (pt.X >= b.Left && pt.X < b.Right && pt.Y >= b.Top && pt.Y < b.Bottom)
                {
                    return s.Monitor;
                }
            }
        }
        return (_shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0]).Monitor;
    }

    private void HandleSpotlightClipboardPaste(nint targetHwnd, ClipboardEntry entry)
    {
        try
        {
            if (entry.Kind == ClipboardEntryKind.Image && entry.ImagePngBytes is { Length: > 0 } png)
            {
                using var ms = new MemoryStream(png, writable: false);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                Clipboard.SetImage(bmp);
            }
            else if (!string.IsNullOrEmpty(entry.FullText))
            {
                Clipboard.SetDataObject(entry.FullText, true);
            }
        }
        catch
        {
            return;
        }

        if (targetHwnd != 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(80).ConfigureAwait(false);
                if (WindowTracker.ActivateWindow(targetHwnd))
                {
                    await Task.Delay(60).ConfigureAwait(false);
                    _systemCommandDispatcher.Dispatch(targetHwnd, new MenuInvokeAction(MenuActionKind.KeyboardShortcut, Shortcut: "Ctrl+V"));
                }
            });
        }
    }

    private void HandleWindowTileRequested(WindowTilePreset preset)
    {
        if (_cleanedUp || _shells.Count == 0 || !_settings.EnableWindowTiling) return;
        nint fg = WindowTracker.GetCurrentForegroundHwnd();
        if (fg == 0) return;

        GetWindowThreadProcessId(fg, out uint pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return;

        var mon = GetCursorMonitor();
        var shell = _shells.FirstOrDefault(s => s.Monitor.Bounds == mon.Bounds)
            ?? _shells.FirstOrDefault(s => s.Monitor.IsPrimary)
            ?? _shells[0];

        // Match ResolveZoomMetricsForWindow (double-click vertical zoom) 1:1: exact 0px flush with MenuBar & Dock capsule!
        int topClearancePx = _settings.AutoHideMenuBarOnMaximized ? 0 : (int)Math.Round(shell.MenuBar.Height * mon.DpiScale);
        int bottomClearancePx = (_settings.DockAutoHide != DockAutoHideMode.Always && shell == _activeDockShell)
            ? (int)Math.Round((_settings.DockIconSize + 24) * mon.DpiScale)
            : 0;
        var snappedRect = WindowTilingService.ApplyTile(fg, mon, preset, topClearancePx, bottomClearancePx);
        if (snappedRect.HasValue)
        {
            _snapOverlay ??= new SnapPreviewOverlayWindow();
            _snapOverlay.FlashRect(snappedRect.Value, mon.DpiScale);
        }
    }

    private void HandleQuickLookRequested(nint fgHwnd, bool isDesktop)
    {
        if (_cleanedUp || _shells.Count == 0 || !_settings.EnableQuickLook || _backdropSampler is null) return;

        if (_quickLook is { IsVisible: true })
        {
            _quickLook.Dismiss();
            ScheduleMemoryTrim();
            return;
        }

        if (fgHwnd == 0) return;
        string? selectedPath = ExplorerSelectionService.TryGetSelectedPathOnSta(fgHwnd, isDesktop);
        if (string.IsNullOrWhiteSpace(selectedPath)) return;

        _quickLook ??= new QuickLookWindow(_backdropSampler, _settings, ResolveIsDarkMode(_settings));
        _quickLook.ShowPreview(selectedPath, GetCursorMonitor());
    }

    private void HandleDragShakeDetected(int screenPxX, int screenPxY)
    {
        if (_cleanedUp || _shells.Count == 0 || !_settings.EnableFileShelf) return;
        var shelf = EnsureFileShelf();
        shelf?.SummonNearPoint(screenPxX, screenPxY, GetCursorMonitor());
    }

    private FileShelfWindow? EnsureFileShelf()
    {
        if (_backdropSampler is null) return null;
        _fileShelf ??= new FileShelfWindow(_backdropSampler, _settings, ResolveIsDarkMode(_settings));
        return _fileShelf;
    }

    private void ToggleFileShelf(MonitorContext monitor)
    {
        var shelf = EnsureFileShelf();
        shelf?.ToggleOnMonitor(monitor);
    }

    private void TogglePureDesktopIcons()
    {
        bool nowVisible = DesktopIconService.ToggleDesktopIcons();
        _dynamicIsland?.ShowStatusPulse(nowVisible ? "🖥" : "✦", nowVisible ? "已显示桌面图标" : "纯净桌面已开启");
    }

    private void ShowStandByClock(MonitorContext monitor)
    {
        if (_cleanedUp) return;
        _standByClock ??= new StandByClockWindow();
        _standByClock.ShowOnMonitor(monitor);
    }

    private void CheckStandByIdle()
    {
        if (_cleanedUp || !_settings.EnableStandByScreenSaver || _shells.Count == 0) return;
        if (_standByClock is { IsVisible: true }) return;
        if (_winKeyHook is { IsFullscreenActive: true }) return;

        int thresholdMin = Math.Clamp(_settings.StandByIdleMinutes, 1, 120);
        if (IdleMonitorService.GetIdleTime() >= TimeSpan.FromMinutes(thresholdMin))
        {
            var primary = _shells.FirstOrDefault(s => s.Monitor.IsPrimary) ?? _shells[0];
            ShowStandByClock(primary.Monitor);
        }
    }

    private void HandleSpotlightSystemCommand(string commandId)
    {
        switch (commandId)
        {
            case "cmd:lock":
                LockWorkStation();
                break;
            case "cmd:sleep":
                SetSuspendState(false, false, false);
                break;
            case "cmd:restart":
                Process.Start(new ProcessStartInfo("shutdown", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false });
                break;
            case "cmd:shutdown":
                Process.Start(new ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
                break;
            case "cmd:theme-dark":
                ApplyUpdatedSettings(_settings with { Theme = ThemeMode.Dark });
                break;
            case "cmd:theme-light":
                ApplyUpdatedSettings(_settings with { Theme = ThemeMode.Light });
                break;
            case "cmd:theme-system":
                ApplyUpdatedSettings(_settings with { Theme = ThemeMode.System });
                break;
            case "cmd:tint-clear":
                ApplyUpdatedSettings(_settings with { GlassTint = GlassTintStyle.Clear });
                _dynamicIsland?.ShowStatusPulse("✦", "玻璃材质", "纯净透明");
                break;
            case "cmd:tint-tinted":
                ApplyUpdatedSettings(_settings with { GlassTint = GlassTintStyle.Tinted });
                _dynamicIsland?.ShowStatusPulse("✦", "玻璃材质", "壁纸自适应染色");
                break;
            case "cmd:tint-dark":
                ApplyUpdatedSettings(_settings with { GlassTint = GlassTintStyle.Dark });
                _dynamicIsland?.ShowStatusPulse("✦", "玻璃材质", "深邃磨砂");
                break;
            case "cmd:toggle-desktop-icons":
                TogglePureDesktopIcons();
                break;
            case "cmd:standby-clock":
                ShowStandByClock(GetCursorMonitor());
                break;
            case "cmd:file-shelf":
                ToggleFileShelf(GetCursorMonitor());
                break;
            case "cmd:clipboard-clear":
                _clipboardStore.Clear();
                _dynamicIsland?.ShowStatusPulse("📋", "剪贴板历史已清空");
                break;
            case "cmd:tile-left":
                HandleWindowTileRequested(WindowTilePreset.LeftHalf);
                break;
            case "cmd:tile-right":
                HandleWindowTileRequested(WindowTilePreset.RightHalf);
                break;
            case "cmd:tile-center":
                HandleWindowTileRequested(WindowTilePreset.Center);
                break;
            case "cmd:empty-bin":
                _recycleBinService?.Empty(0);
                RefreshDockItems();
                break;
            case "cmd:settings":
                OpenQuickSettings();
                break;
            case "cmd:win-settings":
                try { Process.Start(new ProcessStartInfo("ms-settings:") { UseShellExecute = true }); } catch { }
                break;
            case "cmd:restore-taskbar":
                CleanupSafe();
                Shutdown(0);
                break;
        }
    }

    private void OpenQuickSettings()
    {
        if (_backdropSampler is null) return;
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new QuickSettingsWindow(
            _settings,
            _backdropSampler,
            ResolveIsDarkMode(_settings),
            ApplyUpdatedSettings,
            () =>
            {
                CleanupSafe();
                Shutdown(0);
            },
            ExportDiagnosticsReport,
            HandleSpotlightSystemCommand,
            ImportWindowsTaskbarPinsIntoDock);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            ScheduleMemoryTrim();
        };
        _settingsWindow.Show();
    }

    private string? ExportDiagnosticsReport()
    {
        try
        {
            var monitors = _shells.Select(s => s.Monitor).ToList();
            if (monitors.Count == 0) monitors = MonitorContext.GetAllMonitors().ToList();
            string crashLog = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TahoeDesk",
                "crash.log");
            string report = DiagnosticsReportBuilder.BuildReport(
                _settings,
                monitors,
                _backdropSampler?.Health ?? TahoeDesk.Core.Glass.SamplerHealth.FallbackDegraded,
                crashLog);
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string outPath = Path.Combine(desktop, $"TahoeDesk-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(outPath, report);
            return outPath;
        }
        catch
        {
            return null;
        }
    }

    private void LaunchWatchdog(int? restoreAutoHideState = null)
    {
        try
        {
            int pid = Environment.ProcessId;
            string eventName = $"Global\\TahoeDesk_CleanExit_{pid}";
            _cleanExitEvent = new EventWaitHandle(false, EventResetMode.ManualReset, eventName);

            string watchdogExe = Path.Combine(AppContext.BaseDirectory, "TahoeDesk.Watchdog.exe");
            if (File.Exists(watchdogExe))
            {
                string extra = restoreAutoHideState.HasValue ? $" --restore-autohide {restoreAutoHideState.Value}" : string.Empty;
                Process.Start(new ProcessStartInfo
                {
                    FileName = watchdogExe,
                    Arguments = $"--parent-pid {pid} --clean-event {eventName}{extra}",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
        }
        catch { }
    }

    private (int Total, int Added) ImportWindowsTaskbarPinsIntoDock()
    {
        var imported = TaskbarPinnedAppsImporter.ImportFromWindowsTaskbar();
        if (imported.Count == 0)
        {
            return (0, 0);
        }

        var merged = TaskbarPinnedAppsImporter.MergePinnedApps(_settings.PinnedAppPaths, imported, out int added);
        if (added > 0 || !_settings.HasImportedTaskbarPins)
        {
            ApplyUpdatedSettings(_settings with
            {
                PinnedAppPaths = merged,
                HasImportedTaskbarPins = true
            });
        }
        return (imported.Count, added);
    }

    private static GlassSettings SeedDefaultPins(GlassSettings baseSettings)
    {
        var taskbarPins = TaskbarPinnedAppsImporter.ImportFromWindowsTaskbar();
        List<string> pinnedApps;
        if (taskbarPins.Count > 0)
        {
            pinnedApps = [.. taskbarPins];
        }
        else
        {
            string[] candidateApps =
            [
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Google\Chrome\Application\chrome.exe",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\Microsoft VS Code\Code.exe"),
                @"C:\Windows\System32\notepad.exe"
            ];
            pinnedApps = candidateApps.Where(File.Exists).ToList();
        }

        string downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var pinnedFolders = Directory.Exists(downloads) ? new List<string> { downloads } : [];

        return baseSettings with
        {
            PinnedAppPaths = pinnedApps,
            HasImportedTaskbarPins = true,
            PinnedFolderPaths = pinnedFolders
        };
    }

    private static bool ResolveIsDarkMode(GlassSettings settings) => settings.Theme switch
    {
        ThemeMode.Dark => true,
        ThemeMode.Light => false,
        _ => WindowInteropHelperEx.IsSystemDarkTheme()
    };

    private void CleanupSafe()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;

        try { SystemEvents.SessionEnding -= OnSessionEnding; } catch { }
        try { SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged; } catch { }
        try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
        try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }
        try { SystemEvents.UserPreferenceChanged -= OnAppUserPreferenceChanged; } catch { }
        try { _imeKeyDebounceTimer?.Dispose(); } catch { }
        try { _settingsSaveDebounceTimer?.Dispose(); FlushPendingSettingsSave(); } catch { }
        try { _displayRebuildDebounceTimer?.Stop(); } catch { }
        try { _multiMonitorDockTimer?.Stop(); } catch { }
        try { _periodicRefreshTimer?.Stop(); } catch { }
        try { _foregroundReconcileTimer?.Stop(); } catch { }
        try { _indexRefreshTimer?.Stop(); } catch { }
        try { _dockDebounceTimer?.Stop(); } catch { }
        try { _idleCheckTimer?.Stop(); } catch { }
        try { _clipboardWatcher?.Dispose(); } catch { }
        try { _winKeyHook?.Dispose(); } catch { }
        try { _hotkeyManager?.Dispose(); } catch { }
        try { _toastWatcher?.Dispose(); } catch { }
        try { _hotCornerService?.Dispose(); } catch { }
        try { _volumeWatcher?.Dispose(); } catch { }
        try { _windowTracker?.Dispose(); } catch { }
        try { _notificationBanner?.Close(); } catch { }
        try { _notificationCenter?.Close(); } catch { }
        try { _volumeHud?.Close(); } catch { }
        try { _desktopWidgets?.Close(); } catch { }
        try { _stageManager?.RestoreAllParkedWindows(); _stageManager?.Close(); } catch { }
        try { _appSwitcher?.Close(); } catch { }
        try { _dynamicIsland?.StopAndDispose(); _dynamicIsland?.Close(); } catch { }
        try { _fileShelf?.Close(); } catch { }
        try { _quickLook?.Close(); } catch { }
        try { _snapOverlay?.Close(); } catch { }
        try { _standByClock?.Close(); } catch { }
        try { _menuCoordinator?.Dispose(); } catch { }
        // Wallpaper-Engine-safe shutdown sequence:
        // 1. Destroy our proxy Shell_TrayWnd FIRST so no app can message a dying proxy window.
        // 2. Unregister AppBars, restore original auto-hide state, and show Explorer's real native taskbar.
        // 3. Broadcast TaskbarCreated LAST via _trayProxyHost.Dispose() so all apps cleanly re-bind to Explorer!
        try { _trayProxyHost?.DestroyProxyWindowOnly(); } catch { }
        try
        {
            if (_taskbarNative is not null)
            {
                foreach (var s in _shells)
                {
                    if (!s.Monitor.IsPrimary)
                    {
                        _taskbarNative.UnregisterAppBar(s.MenuBar.Hwnd);
                    }
                }
            }
        }
        catch { }
        try { _taskbarController?.Release(); } catch { }
        try
        {
            // Explicitly disable Windows native taskbar auto-hide (0) AFTER showing Shell_TrayWnd so native taskbar stays visibly docked on exit!
            Win32TaskbarNative.SetTaskbarAutoHideState(_originalTaskbarAutoHideState ?? 0);
            _originalTaskbarAutoHideState = null;
        }
        catch { }
        try { _trayProxyHost?.Dispose(); } catch { }
        try { _backdropSampler?.Dispose(); } catch { }
        try { _cleanExitEvent?.Set(); } catch { }
        try { _cleanExitEvent?.Dispose(); } catch { }
        try { _singleInstanceMutex?.ReleaseMutex(); _singleInstanceMutex?.Dispose(); } catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        CleanupSafe();
        base.OnExit(e);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ANIMATIONINFO { public uint cbSize; public int iMinAnimate; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref ANIMATIONINFO pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, int dwFlags, System.Text.StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();

    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.Bool)] bool hibernate, [MarshalAs(UnmanagedType.Bool)] bool forceCritical, [MarshalAs(UnmanagedType.Bool)] bool disableWakeEvent);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(nint hProcess);
}
