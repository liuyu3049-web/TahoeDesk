using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Settings;

public partial class QuickSettingsWindow : Window
{
    private readonly Action<GlassSettings> _onUpdated;
    private readonly Action _onRestoreAndExit;
    private readonly Func<string?>? _onExportDiagnostics;
    private readonly Action<string>? _onQuickCommand;
    private readonly Func<(int Total, int Added)>? _onImportTaskbarPins;
    private GlassSettings _current;
    private bool _isDarkMode;
    private bool _loading = true;
    private int _activeTabIndex;

    public QuickSettingsWindow(
        GlassSettings settings,
        DxgiBackdropSampler sampler,
        bool isDarkMode,
        Action<GlassSettings> onUpdated,
        Action onRestoreAndExit,
        Func<string?>? onExportDiagnostics = null,
        Action<string>? onQuickCommand = null,
        Func<(int Total, int Added)>? onImportTaskbarPins = null)
    {
        _ = sampler;
        InitializeComponent();
        _current = settings;
        _onUpdated = onUpdated;
        _onRestoreAndExit = onRestoreAndExit;
        _onExportDiagnostics = onExportDiagnostics;
        _onQuickCommand = onQuickCommand;
        _onImportTaskbarPins = onImportTaskbarPins;

        WindowInteropHelperEx.SetUnifiedShellCardOpacity(settings.WindowOpacity);
        LiquidGlassSurface.ConfigureGlobalOverlayOpacity(settings.WindowOpacity);
        ApplyWindowTheme(isDarkMode);

        SourceInitialized += (_, _) => ApplyNativeGlass();

        SelectComboByTag(ThemeCombo, settings.Theme.ToString());
        SelectComboByTag(OpacityCombo, settings.OpacityPreset.ToString());
        double clampedWinOpacity = Math.Clamp(settings.WindowOpacity, 0.45, 1.0);
        WindowOpacitySlider.Value = clampedWinOpacity;
        WindowOpacityValueText.Text = $"{Math.Round(clampedWinOpacity * 100)}%";
        SelectComboByTag(GlassTintCombo, settings.GlassTint.ToString());
        SelectComboByTag(AutoHideCombo, settings.DockAutoHide.ToString());
        MenuBarStyleMode effectiveStyle = settings.MenuBarStyle == MenuBarStyleMode.Transparent && settings.ShowMenuBarBackground
            ? MenuBarStyleMode.System
            : settings.MenuBarStyle;
        SelectComboByTag(MenuBarStyleCombo, effectiveStyle.ToString());
        MbTrayCheck.IsChecked = settings.ShowMenuBarTray;
        MbWeatherCheck.IsChecked = settings.ShowMenuBarWeather;
        MbImeCheck.IsChecked = settings.ShowMenuBarIme;
        MbBtCheck.IsChecked = settings.ShowMenuBarBluetooth;
        MbBatteryCheck.IsChecked = settings.ShowMenuBarBattery;
        MbWifiCheck.IsChecked = settings.ShowMenuBarWifiIcon;
        MbSpotlightCheck.IsChecked = settings.ShowMenuBarSpotlight;
        MbNowPlayingCheck.IsChecked = settings.ShowMenuBarNowPlaying;
        ColorTrayIconsCheck.IsChecked = settings.ColorMenuBarTrayIcons;
        AutoHideMenuBarCheck.IsChecked = settings.AutoHideMenuBarOnMaximized;
        RebuildMenuBarOrderList();
        RemoteDesktopGlassCheck.IsChecked = settings.RemoteDesktopSafeGlass;
        DynamicIslandCheck.IsChecked = settings.EnableDynamicIsland;
        ClipboardHistoryCheck.IsChecked = settings.EnableClipboardHistory;
        FileShelfCheck.IsChecked = settings.EnableFileShelf;
        WindowTilingCheck.IsChecked = settings.EnableWindowTiling;
        QuickLookCheck.IsChecked = settings.EnableQuickLook;
        StandByCheck.IsChecked = settings.EnableStandByScreenSaver;
        SelectComboByTag(StandByMinutesCombo, settings.StandByIdleMinutes.ToString());
        IconSizeSlider.Value = settings.DockIconSize;
        IconSizeValueText.Text = $"{settings.DockIconSize} px";
        MagnificationCheck.IsChecked = settings.DockMagnificationEnabled;
        MagScaleSlider.Value = settings.DockMagnificationScale;
        MagScaleValueText.Text = $"{settings.DockMagnificationScale:0.0#}\u00D7";
        HarmonizeIconsCheck.IsChecked = settings.HarmonizeDockIcons;
        RecentAppsCheck.IsChecked = settings.ShowRecentApps;
        WinKeyLaunchpadCheck.IsChecked = settings.InterceptWinKeyForLaunchpad;
        WinNumberDockCheck.IsChecked = settings.EnableWinNumberDockHotkeys;
        DockPreviewCheck.IsChecked = settings.EnableDockWindowPreview;
        ShowVolumeHudCheck.IsChecked = settings.ShowVolumeHud;
        DesktopWidgetsCheck.IsChecked = settings.ShowDesktopWidgets;
        SelectComboByTag(WidgetMaterialCombo, settings.WidgetMaterial.ToString());
        SelectComboByTag(WidgetSizeCombo, settings.WidgetSize.ToString());
        WidgetClockCheck.IsChecked = settings.WidgetClockEnabled;
        WidgetSystemCheck.IsChecked = settings.WidgetSystemMonitorEnabled;
        WidgetNotesCheck.IsChecked = settings.WidgetNotesEnabled;
        WidgetNowPlayingCheck.IsChecked = settings.WidgetNowPlayingEnabled;
        WidgetTodoCheck.IsChecked = settings.WidgetTodoEnabled;
        WidgetPomodoroCheck.IsChecked = settings.WidgetPomodoroEnabled;
        WidgetWeatherCheck.IsChecked = settings.WidgetWeatherEnabled;
        WeatherCityBox.Text = settings.WidgetWeatherCity ?? string.Empty;
        WeatherCityBoxPlaceholder.Visibility = string.IsNullOrEmpty(WeatherCityBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        StageManagerCheck.IsChecked = settings.EnableStageManager;
        StageRightCheck.IsChecked = settings.StageManagerOnRight;
        StageAutoHideCheck.IsChecked = settings.StageManagerAutoHide;
        StageCloseBtnCheck.IsChecked = settings.StageManagerCloseButton;
        StageDragMergeCheck.IsChecked = settings.StageManagerDragMerge;
        StageAvoidCheck.IsChecked = settings.StageManagerAvoidOverlap;
        MacAppSwitcherCheck.IsChecked = settings.EnableMacAppSwitcher;
        SelectComboByTag(HotCornerTLCombo, settings.HotCornerTopLeft.ToString());
        SelectComboByTag(HotCornerTRCombo, settings.HotCornerTopRight.ToString());
        SelectComboByTag(HotCornerBLCombo, settings.HotCornerBottomLeft.ToString());
        SelectComboByTag(HotCornerBRCombo, settings.HotCornerBottomRight.ToString());
        SelectComboByTag(HotCornerDelayCombo, settings.HotCornerDelayMs.ToString());
        SelectComboByTag(LaunchpadColsCombo, settings.LaunchpadColumns.ToString());
        SelectComboByTag(LaunchpadRowsCombo, settings.LaunchpadRows.ToString());
        SelectComboByTag(NotificationDurationCombo, settings.NotificationDurationSeconds.ToString());
        AutoStartCheck.IsChecked = AutoStartService.IsEnabled();
        VersionFooterText.Text = $"TahoeDesk v{DiagnosticsReportBuilder.AppVersion}";
        SelectNavTab(0);
        _loading = false;

        MouseLeftButtonDown += (_, _) =>
        {
            try { DragMove(); } catch { }
        };
    }

    /// <summary>
    /// Keeps _current synced with runtime mutations (e.g., dragging Desktop Widgets or pinning Dock apps)
    /// so toggling checkboxes in an open Settings window never reverts widget position or notes!
    /// </summary>
    public void SyncExternalSettings(GlassSettings latest)
    {
        _current = latest;
        string city = latest.WidgetWeatherCity ?? string.Empty;
        if (!string.Equals(WeatherCityBox.Text, city, StringComparison.Ordinal))
        {
            _loading = true;
            WeatherCityBox.Text = city;
            WeatherCityBoxPlaceholder.Visibility = string.IsNullOrEmpty(city) ? Visibility.Visible : Visibility.Collapsed;
            _loading = false;
        }
        _loading = true;
        SelectComboByTag(WidgetSizeCombo, latest.WidgetSize.ToString());
        SelectComboByTag(WidgetMaterialCombo, latest.WidgetMaterial.ToString());
        _loading = false;
    }

    private void ApplyNativeGlass()
    {
        bool effectiveDark = _current.GlassTint == GlassTintStyle.Dark || _isDarkMode;
        WindowInteropHelperEx.SetUnifiedShellCardOpacity(_current.WindowOpacity);
        WindowInteropHelperEx.ApplyUnifiedShellCard(ShellCard, effectiveDark);
    }

    private void ApplyWindowTheme(bool isDarkMode)
    {
        static SolidColorBrush Frozen(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        _isDarkMode = isDarkMode;
        bool effectiveDark = _current.GlassTint == GlassTintStyle.Dark || isDarkMode;
        ApplyNativeGlass();
        Resources["SettingsFgBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFF, 0x0A, 0x0C, 0x12));
        Resources["SettingsSubtleBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0xD6, 0xE6, 0xEC, 0xF5) : Color.FromArgb(0xD8, 0x26, 0x2C, 0x38));
        Resources["SettingsCardBgBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x96, 0xFF, 0xFF, 0xFF));
        Resources["SettingsCardBorderBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0x34, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
        Resources["SettingsCloseBgBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1E, 0x00, 0x00, 0x00));
        Resources["SettingsSidebarBgBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0x26, 0x00, 0x00, 0x00) : Color.FromArgb(0x10, 0x10, 0x18, 0x28));
        Resources["SettingsDividerBrush"] = Frozen(
            effectiveDark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
        Resources["SettingsNavActiveBgBrush"] = Frozen(Color.FromArgb(0xE0, 0x0A, 0x84, 0xFF));
        UpdateSidebarSelectionVisuals();
        if (!_loading)
        {
            RebuildMenuBarOrderList();
        }
    }

    private void OnNavTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx))
        {
            SelectNavTab(idx);
        }
    }

    private void SelectNavTab(int index)
    {
        _activeTabIndex = Math.Clamp(index, 0, 5);
        PageAppearance.Visibility = _activeTabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PageMenuBar.Visibility = _activeTabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PageDock.Visibility = _activeTabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        PageDesktop.Visibility = _activeTabIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        PageHotCorners.Visibility = _activeTabIndex == 4 ? Visibility.Visible : Visibility.Collapsed;
        PageGeneral.Visibility = _activeTabIndex == 5 ? Visibility.Visible : Visibility.Collapsed;

        (PageTitleText.Text, PageSubtitleText.Text) = _activeTabIndex switch
        {
            0 => ("外观与玻璃", "调整深浅主题、液态玻璃通透质感与桌面快捷预览"),
            1 => ("顶部菜单栏", "自定义菜单栏材质、系统托盘风格与右侧图标顺序"),
            2 => ("程序坞与启动台", "调整 Dock 尺寸、缩放动效、多屏自动隐藏与启动台网格"),
            3 => ("桌面与调度", "配置桌面小组件、天气定位、3D 台前调度与应用切换"),
            4 => ("屏幕触发角", "为屏幕四个角落分配快捷动作与防误触停留时间"),
            _ => ("效率与通用", "开关灵动胶囊、剪贴板、文件暂存架、分屏、通知与自启动")
        };

        UpdateSidebarSelectionVisuals();
        ContentScrollViewer.ScrollToHome();
    }

    private void UpdateSidebarSelectionVisuals()
    {
        if (NavAppearanceBtn is null) return;
        Button[] navButtons = [NavAppearanceBtn, NavMenuBarBtn, NavDockBtn, NavDesktopBtn, NavHotCornersBtn, NavGeneralBtn];
        var activeBg = Resources["SettingsNavActiveBgBrush"] as Brush ?? Brushes.DodgerBlue;
        var normalFg = Resources["SettingsFgBrush"] as Brush ?? Brushes.Black;

        for (int i = 0; i < navButtons.Length; i++)
        {
            bool active = i == _activeTabIndex;
            navButtons[i].Background = active ? activeBg : Brushes.Transparent;
            navButtons[i].Foreground = active ? Brushes.White : normalFg;
        }
    }

    private static void SelectComboByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static readonly Dictionary<string, string> MenuBarItemLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Tray"] = "托盘图标区",
        ["Ime"] = "输入法",
        ["Weather"] = "天气",
        ["Bluetooth"] = "蓝牙",
        ["Battery"] = "电池电量",
        ["Wifi"] = "Wi-Fi 网络",
        ["NowPlaying"] = "音乐播放条",
        ["Spotlight"] = "聚焦搜索",
        ["ControlCenter"] = "控制中心",
        ["Clock"] = "日期与时间"
    };

    private void RebuildMenuBarOrderList()
    {
        MenuBarOrderListPanel.Children.Clear();
        var order = new List<string>(GlassSettings.NormalizeMenuBarItemOrder(_current.MenuBarItemOrder));
        var btnStyle = TryFindResource("RoundedGlassButtonStyle") as Style;

        for (int i = 0; i < order.Count; i++)
        {
            int idx = i;
            string id = order[i];
            string label = MenuBarItemLabels.TryGetValue(id, out string? cn) ? cn : id;

            var row = new DockPanel { Margin = new Thickness(4, 3, 6, 3) };

            var rightBtn = new Button
            {
                Content = "↓",
                ToolTip = "向右移动",
                Width = 26,
                Height = 22,
                FontSize = 11,
                IsEnabled = idx < order.Count - 1,
                Style = btnStyle,
                Background = Resources["SettingsCardBgBrush"] as Brush,
                Foreground = Resources["SettingsFgBrush"] as Brush
            };
            DockPanel.SetDock(rightBtn, System.Windows.Controls.Dock.Right);
            rightBtn.Click += (_, _) => MoveMenuBarOrderItem(idx, idx + 1);

            var leftBtn = new Button
            {
                Content = "↑",
                ToolTip = "向左移动",
                Width = 26,
                Height = 22,
                Margin = new Thickness(0, 0, 4, 0),
                FontSize = 11,
                IsEnabled = idx > 0,
                Style = btnStyle,
                Background = Resources["SettingsCardBgBrush"] as Brush,
                Foreground = Resources["SettingsFgBrush"] as Brush
            };
            DockPanel.SetDock(leftBtn, System.Windows.Controls.Dock.Right);
            leftBtn.Click += (_, _) => MoveMenuBarOrderItem(idx, idx - 1);

            var title = new TextBlock
            {
                Text = $"{idx + 1}. {label}",
                FontSize = 11.5,
                Foreground = Resources["SettingsFgBrush"] as Brush,
                VerticalAlignment = VerticalAlignment.Center
            };

            row.Children.Add(rightBtn);
            row.Children.Add(leftBtn);
            row.Children.Add(title);
            MenuBarOrderListPanel.Children.Add(row);
        }
    }

    private void MoveMenuBarOrderItem(int fromIndex, int toIndex)
    {
        var order = new List<string>(GlassSettings.NormalizeMenuBarItemOrder(_current.MenuBarItemOrder));
        if (fromIndex < 0 || fromIndex >= order.Count || toIndex < 0 || toIndex >= order.Count) return;
        (order[fromIndex], order[toIndex]) = (order[toIndex], order[fromIndex]);
        _current = _current with { MenuBarItemOrder = order };
        RebuildMenuBarOrderList();
        _onUpdated(_current);
    }

    private void OnResetMenuBarOrderClick(object sender, RoutedEventArgs e)
    {
        _current = _current with { MenuBarItemOrder = GlassSettings.DefaultMenuBarItemOrder };
        RebuildMenuBarOrderList();
        _onUpdated(_current);
    }

    private void OnComboDropDownOpened(object? sender, EventArgs e)
    {
        if (sender is ComboBox combo && combo.Template?.FindName("PART_Popup", combo) is Popup popup)
        {
            WindowInteropHelperEx.ExcludeVisualFromCapture(popup.Child);
        }
    }

    private void OnSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;

        var theme = Enum.TryParse<ThemeMode>((ThemeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var t) ? t : _current.Theme;
        var opacity = Enum.TryParse<GlassOpacityPreset>((OpacityCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var o) ? o : _current.OpacityPreset;
        var glassTint = Enum.TryParse<GlassTintStyle>((GlassTintCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var gt) ? gt : _current.GlassTint;
        var menuBarStyle = Enum.TryParse<MenuBarStyleMode>((MenuBarStyleCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var mbs) ? mbs : _current.MenuBarStyle;
        var widgetMaterial = Enum.TryParse<WidgetMaterialMode>((WidgetMaterialCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var wm) ? wm : _current.WidgetMaterial;
        var widgetSize = Enum.TryParse<WidgetSizePreset>((WidgetSizeCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var ws) ? ws : _current.WidgetSize;
        int standByMin = int.TryParse((StandByMinutesCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int sm) ? sm : _current.StandByIdleMinutes;
        var autoHide = Enum.TryParse<DockAutoHideMode>((AutoHideCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var a) ? a : _current.DockAutoHide;
        int lpCols = int.TryParse((LaunchpadColsCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int c) ? c : _current.LaunchpadColumns;
        int lpRows = int.TryParse((LaunchpadRowsCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int r) ? r : _current.LaunchpadRows;
        int notifSec = int.TryParse((NotificationDurationCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int ns) ? ns : _current.NotificationDurationSeconds;
        var hcTL = Enum.TryParse<HotCornerAction>((HotCornerTLCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var tl) ? tl : _current.HotCornerTopLeft;
        var hcTR = Enum.TryParse<HotCornerAction>((HotCornerTRCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var tr) ? tr : _current.HotCornerTopRight;
        var hcBL = Enum.TryParse<HotCornerAction>((HotCornerBLCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var bl) ? bl : _current.HotCornerBottomLeft;
        var hcBR = Enum.TryParse<HotCornerAction>((HotCornerBRCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out var br) ? br : _current.HotCornerBottomRight;
        int hcDelay = int.TryParse((HotCornerDelayCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString(), out int hd) ? hd : _current.HotCornerDelayMs;

        double winOpacity = Math.Round(Math.Clamp(WindowOpacitySlider.Value, 0.45, 1.0), 2);
        WindowOpacityValueText.Text = $"{Math.Round(winOpacity * 100)}%";
        int iconSizePx = (int)Math.Round(IconSizeSlider.Value);
        IconSizeValueText.Text = $"{iconSizePx} px";
        double magScale = Math.Round(MagScaleSlider.Value, 2);
        MagScaleValueText.Text = $"{magScale:0.0#}\u00D7";

        _current = _current with
        {
            Theme = theme,
            OpacityPreset = opacity,
            GlassTint = glassTint,
            WindowOpacity = winOpacity,
            MenuBarStyle = menuBarStyle,
            ShowMenuBarBackground = menuBarStyle != MenuBarStyleMode.Transparent,
            ShowMenuBarTray = MbTrayCheck.IsChecked == true,
            ShowMenuBarWeather = MbWeatherCheck.IsChecked == true,
            ShowMenuBarIme = MbImeCheck.IsChecked == true,
            ShowMenuBarBluetooth = MbBtCheck.IsChecked == true,
            ShowMenuBarBattery = MbBatteryCheck.IsChecked == true,
            ShowMenuBarWifiIcon = MbWifiCheck.IsChecked == true,
            ShowMenuBarSpotlight = MbSpotlightCheck.IsChecked == true,
            ShowMenuBarNowPlaying = MbNowPlayingCheck.IsChecked == true,
            ColorMenuBarTrayIcons = ColorTrayIconsCheck.IsChecked == true,
            AutoHideMenuBarOnMaximized = AutoHideMenuBarCheck.IsChecked == true,
            RemoteDesktopSafeGlass = RemoteDesktopGlassCheck.IsChecked == true,
            EnableDynamicIsland = DynamicIslandCheck.IsChecked == true,
            EnableStageManager = StageManagerCheck.IsChecked == true,
            StageManagerOnRight = StageRightCheck.IsChecked == true,
            StageManagerAutoHide = StageAutoHideCheck.IsChecked == true,
            StageManagerCloseButton = StageCloseBtnCheck.IsChecked == true,
            StageManagerDragMerge = StageDragMergeCheck.IsChecked == true,
            StageManagerAvoidOverlap = StageAvoidCheck.IsChecked == true,
            EnableClipboardHistory = ClipboardHistoryCheck.IsChecked == true,
            EnableFileShelf = FileShelfCheck.IsChecked == true,
            EnableWindowTiling = WindowTilingCheck.IsChecked == true,
            EnableQuickLook = QuickLookCheck.IsChecked == true,
            EnableStandByScreenSaver = StandByCheck.IsChecked == true,
            StandByIdleMinutes = standByMin,
            DockIconSize = (int)Math.Round(IconSizeSlider.Value),
            DockMagnificationEnabled = MagnificationCheck.IsChecked == true,
            DockMagnificationScale = Math.Round(MagScaleSlider.Value, 2),
            DockAutoHide = autoHide,
            HarmonizeDockIcons = HarmonizeIconsCheck.IsChecked == true,
            ShowRecentApps = RecentAppsCheck.IsChecked == true,
            InterceptWinKeyForLaunchpad = WinKeyLaunchpadCheck.IsChecked == true,
            EnableWinNumberDockHotkeys = WinNumberDockCheck.IsChecked == true,
            EnableDockWindowPreview = DockPreviewCheck.IsChecked == true,
            ShowVolumeHud = ShowVolumeHudCheck.IsChecked == true,
            ShowDesktopWidgets = DesktopWidgetsCheck.IsChecked == true,
            WidgetMaterial = widgetMaterial,
            WidgetSize = widgetSize,
            WidgetClockEnabled = WidgetClockCheck.IsChecked == true,
            WidgetSystemMonitorEnabled = WidgetSystemCheck.IsChecked == true,
            WidgetNotesEnabled = WidgetNotesCheck.IsChecked == true,
            WidgetNowPlayingEnabled = WidgetNowPlayingCheck.IsChecked == true,
            WidgetTodoEnabled = WidgetTodoCheck.IsChecked == true,
            WidgetPomodoroEnabled = WidgetPomodoroCheck.IsChecked == true,
            WidgetWeatherEnabled = WidgetWeatherCheck.IsChecked == true,
            EnableMacAppSwitcher = MacAppSwitcherCheck.IsChecked == true,
            HotCornerTopLeft = hcTL,
            HotCornerTopRight = hcTR,
            HotCornerBottomLeft = hcBL,
            HotCornerBottomRight = hcBR,
            HotCornerDelayMs = hcDelay,
            LaunchpadColumns = lpCols,
            LaunchpadRows = lpRows,
            NotificationDurationSeconds = notifSec
        };

        bool resolvedDark = theme switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => WindowInteropHelperEx.IsSystemDarkTheme()
        };

        WindowInteropHelperEx.SetUnifiedShellCardOpacity(winOpacity);
        LiquidGlassSurface.ConfigureGlobalOverlayOpacity(winOpacity);
        ApplyWindowTheme(resolvedDark);
        _onUpdated(_current);
    }

    private void OnAutoStartChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        string? exePath = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            AutoStartService.SetEnabled(AutoStartCheck.IsChecked == true, exePath);
        }
    }

    private void OnExportDiagnosticsClick(object sender, RoutedEventArgs e)
    {
        string? savedPath = _onExportDiagnostics?.Invoke();
        if (!string.IsNullOrWhiteSpace(savedPath))
        {
            DiagStatusText.Text = $"已导出至桌面：{System.IO.Path.GetFileName(savedPath)}";
        }
        else
        {
            DiagStatusText.Text = "导出失败，请重试";
        }
    }

    private void OnToggleDesktopIconsClick(object sender, RoutedEventArgs e)
        => _onQuickCommand?.Invoke("cmd:toggle-desktop-icons");

    private void OnPreviewStandByClick(object sender, RoutedEventArgs e)
        => _onQuickCommand?.Invoke("cmd:standby-clock");

    private void OnImportTaskbarPinsClick(object sender, RoutedEventArgs e)
    {
        if (_onImportTaskbarPins is null) return;
        var (total, added) = _onImportTaskbarPins();
        TaskbarImportStatusText.Text = added > 0
            ? $"已新增导入 {added} 个任务栏固定应用"
            : (total > 0 ? $"任务栏 {total} 个固定应用已在程序坞中" : "未检测到 Windows 任务栏固定应用");
    }

    private static readonly System.Net.Http.HttpClient SettingsWeatherHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    private void OnWeatherCityBoxChanged(object sender, TextChangedEventArgs e)
    {
        WeatherCityBoxPlaceholder.Visibility = string.IsNullOrEmpty(WeatherCityBox.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnWeatherCityBoxKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Return)
        {
            e.Handled = true;
            _ = ApplySettingsWeatherCityAsync(WeatherCityBox.Text);
        }
    }

    private void OnApplyWeatherCityClick(object sender, RoutedEventArgs e)
        => _ = ApplySettingsWeatherCityAsync(WeatherCityBox.Text);

    private void OnAutoWeatherCityClick(object sender, RoutedEventArgs e)
    {
        WeatherCityBox.Text = string.Empty;
        _ = ApplySettingsWeatherCityAsync(string.Empty);
    }

    private async System.Threading.Tasks.Task ApplySettingsWeatherCityAsync(string? rawQuery)
    {
        string query = (rawQuery ?? string.Empty).Trim();
        WeatherCityCandidatesPanel.Children.Clear();
        WeatherCityCandidatesPanel.Visibility = Visibility.Collapsed;

        if (string.IsNullOrEmpty(query))
        {
            _current = _current with
            {
                WidgetWeatherCity = string.Empty,
                WidgetWeatherLatitude = null,
                WidgetWeatherLongitude = null
            };
            WeatherCityStatusText.Text = "已恢复自动定位";
            WeatherCityStatusText.Visibility = Visibility.Visible;
            _onUpdated(_current);
            return;
        }

        ApplyWeatherCityBtn.IsEnabled = false;
        WeatherCityStatusText.Text = $"正在查询“{query}”…";
        WeatherCityStatusText.Visibility = Visibility.Visible;
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
            var candidates = await WeatherLocationService.SearchCitiesAsync(SettingsWeatherHttp, query, cts.Token);
            if (candidates.Count == 0)
            {
                WeatherCityStatusText.Text = $"未找到“{query}”，建议加上省/市名称（如：安徽太和县）";
                return;
            }

            if (candidates.Count == 1)
            {
                CommitSettingsWeatherCandidate(candidates[0]);
                return;
            }

            WeatherCityStatusText.Text = "找到多个地点，请点击选择准确位置：";
            var roundedStyle = FindResource("RoundedGlassButtonStyle") as Style;
            foreach (var cand in candidates)
            {
                var captured = cand;
                var btn = new Button
                {
                    Content = cand.FullLabel,
                    Style = roundedStyle,
                    Padding = new Thickness(9, 4, 9, 4),
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 6, 5)
                };
                btn.SetResourceReference(Button.BackgroundProperty, "SettingsCloseBgBrush");
                btn.SetResourceReference(Button.ForegroundProperty, "SettingsFgBrush");
                btn.Click += (_, _) => CommitSettingsWeatherCandidate(captured);
                WeatherCityCandidatesPanel.Children.Add(btn);
            }
            WeatherCityCandidatesPanel.Visibility = Visibility.Visible;
        }
        catch
        {
            WeatherCityStatusText.Text = "网络查询失败，请检查网络连接后重试";
        }
        finally
        {
            ApplyWeatherCityBtn.IsEnabled = true;
        }
    }

    private void CommitSettingsWeatherCandidate(WeatherLocationCandidate resolved)
    {
        WeatherCityCandidatesPanel.Children.Clear();
        WeatherCityCandidatesPanel.Visibility = Visibility.Collapsed;
        _current = _current with
        {
            WidgetWeatherCity = resolved.DisplayName,
            WidgetWeatherLatitude = resolved.Latitude,
            WidgetWeatherLongitude = resolved.Longitude
        };
        WeatherCityBox.Text = resolved.DisplayName;
        WeatherCityStatusText.Text = $"已切换至：{resolved.FullLabel}";
        WeatherCityStatusText.Visibility = Visibility.Visible;
        _onUpdated(_current);
    }

    private void OnRestoreAndExitClick(object sender, RoutedEventArgs e)
    {
        Close();
        _onRestoreAndExit();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
