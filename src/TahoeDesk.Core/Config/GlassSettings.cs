using System.Collections.Generic;

namespace TahoeDesk.Core.Config;

public enum ThemeMode
{
    System,
    Light,
    Dark
}

public enum GlassOpacityPreset
{
    Clear,
    Balanced,
    Frosted
}

public enum GlassTintStyle
{
    Clear,
    Tinted,
    Dark
}

public enum DockAutoHideMode
{
    Off,
    Always,
    Smart
}

public enum HotCornerAction
{
    None,
    MissionControl,
    ShowDesktop,
    Launchpad,
    LockScreen,
    NotificationCenter,
    StandByClock,
    FileShelf,
    ToggleDesktopIcons
}

public sealed record GlassSettings
{
    public int SettingsSchemaVersion { get; init; } = 1;
    public ThemeMode Theme { get; init; } = ThemeMode.System;
    public GlassOpacityPreset OpacityPreset { get; init; } = GlassOpacityPreset.Clear;
    public GlassTintStyle GlassTint { get; init; } = GlassTintStyle.Clear;
    public double WindowOpacity { get; init; } = 0.88;
    public bool ShowMenuBarBackground { get; init; } = false;
    public bool ShowMenuBarWifiIcon { get; init; } = false;
    public bool EnableDynamicIsland { get; init; } = true;
    public bool EnableClipboardHistory { get; init; } = true;
    public bool EnableFileShelf { get; init; } = true;
    public bool EnableWindowTiling { get; init; } = true;
    public bool EnableQuickLook { get; init; } = true;
    public bool EnableStandByScreenSaver { get; init; } = false;
    public int StandByIdleMinutes { get; init; } = 5;
    public int DockIconSize { get; init; } = 52;
    public bool DockMagnificationEnabled { get; init; } = true;
    public double DockMagnificationScale { get; init; } = 1.6;
    public DockAutoHideMode DockAutoHide { get; init; } = DockAutoHideMode.Smart;
    public bool ShowRecentApps { get; init; } = true;
    public bool HarmonizeDockIcons { get; init; } = false;
    public bool ShowMinimizedWindowsInDock { get; init; } = false;
    public bool InterceptWinKeyForLaunchpad { get; init; } = true;
    public bool EnableWinNumberDockHotkeys { get; init; } = true;
    public bool EnableDockWindowPreview { get; init; } = true;
    public bool ShowVolumeHud { get; init; } = true;
    public bool ShowDesktopWidgets { get; init; } = false;
    public bool WidgetClockEnabled { get; init; } = true;
    public bool WidgetSystemMonitorEnabled { get; init; } = true;
    public bool WidgetNotesEnabled { get; init; } = true;
    public bool WidgetNowPlayingEnabled { get; init; } = false;
    public bool WidgetTodoEnabled { get; init; } = false;
    public bool WidgetPomodoroEnabled { get; init; } = false;
    public bool WidgetWeatherEnabled { get; init; } = false;
    public string WidgetWeatherCity { get; init; } = string.Empty;
    public double? WidgetWeatherLatitude { get; init; }
    public double? WidgetWeatherLongitude { get; init; }
    public string DesktopNotesText { get; init; } = string.Empty;
    public double WidgetLeftRatio { get; init; } = 0.025;
    public double WidgetTopRatio { get; init; } = 0.06;
    public bool EnableMacAppSwitcher { get; init; } = false;
    public HotCornerAction HotCornerTopLeft { get; init; } = HotCornerAction.None;
    public HotCornerAction HotCornerTopRight { get; init; } = HotCornerAction.None;
    public HotCornerAction HotCornerBottomLeft { get; init; } = HotCornerAction.None;
    public HotCornerAction HotCornerBottomRight { get; init; } = HotCornerAction.None;
    public int HotCornerDelayMs { get; init; } = 250;
    public int LaunchpadColumns { get; init; } = 7;
    public int LaunchpadRows { get; init; } = 5;
    public int NotificationDurationSeconds { get; init; } = 5;
    public string SpotlightHotkey { get; init; } = "Alt+Space";
    public IReadOnlyList<string> PinnedAppPaths { get; init; } = [];
    public bool HasImportedTaskbarPins { get; init; } = false;
    public IReadOnlyList<string> PinnedFolderPaths { get; init; } = [];
    public IReadOnlyList<string> PinnedTrayIconKeys { get; init; } = [];
    public IReadOnlyList<string> OverflowTrayOrderKeys { get; init; } = [];

    public static GlassSettings Default => new() { SettingsSchemaVersion = 5 };
}
