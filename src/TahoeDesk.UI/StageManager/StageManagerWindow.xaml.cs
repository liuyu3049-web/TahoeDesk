using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Optional macOS Stage Manager left-edge workspace strip.
/// Clicking a card switches smoothly to that app group (minimizing the previous foreground app);
/// Shift+Clicking adds that app to the current active stage without minimizing the current app.
/// </summary>
public partial class StageManagerWindow : Window
{
    private const int SW_MINIMIZE = 6;

    private MonitorContext _monitor;
    private bool _isDarkMode;
    private nint _lastForegroundHwnd;
    private IReadOnlyList<WindowInfo> _lastWindows = [];
    private string _lastSignature = string.Empty;

    public StageManagerWindow(MonitorContext monitor, bool isDarkMode)
    {
        _monitor = monitor;
        _isDarkMode = isDarkMode;
        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
        };
    }

    public void UpdateMonitorAndTheme(MonitorContext monitor, bool isDarkMode)
    {
        _monitor = monitor;
        bool themeChanged = _isDarkMode != isDarkMode;
        _isDarkMode = isDarkMode;
        if (themeChanged) _lastSignature = string.Empty;
        Reposition();
    }

    public void UpdateWindows(IReadOnlyList<WindowInfo> windows, nint foregroundHwnd)
    {
        _lastWindows = windows;
        _lastForegroundHwnd = foregroundHwnd;

        var groups = StageManagerCoordinator.BuildSideGroups(windows, foregroundHwnd, maxGroups: 5);
        string sig = string.Join("|", System.Linq.Enumerable.Select(groups, g => $"{g.GroupKey}:{g.WindowHandles.Count}:{(g.IsFlashing ? 1 : 0)}"));
        if (string.Equals(sig, _lastSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastSignature = sig;

        GroupsStack.Children.Clear();
        if (groups.Count == 0)
        {
            if (IsVisible) Hide();
            return;
        }

        var cardBg = new LinearGradientBrush(
            _isDarkMode ? Color.FromArgb(0xC4, 0x22, 0x25, 0x32) : Color.FromArgb(0xD8, 0xFA, 0xFB, 0xFF),
            _isDarkMode ? Color.FromArgb(0xB4, 0x16, 0x19, 0x24) : Color.FromArgb(0xC8, 0xE8, 0xEE, 0xF7),
            90);
        cardBg.Freeze();
        var cardHover = Freeze(_isDarkMode ? Color.FromArgb(0xDC, 0x30, 0x36, 0x48) : Color.FromArgb(0xEC, 0xFF, 0xFF, 0xFF));
        var cardBorder = Freeze(_isDarkMode ? Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x34, 0x00, 0x00, 0x00));
        var fg = Freeze(_isDarkMode ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        var subtle = Freeze(_isDarkMode ? Color.FromArgb(0x9E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x88, 0x12, 0x13, 0x18));

        foreach (var g in groups)
        {
            var dock = new DockPanel { LastChildFill = true };

            if (g.WindowHandles.Count > 1)
            {
                var countPill = new Border
                {
                    CornerRadius = new CornerRadius(7),
                    Padding = new Thickness(5, 1, 5, 1),
                    Background = Freeze(Color.FromArgb(0xCC, 0x0A, 0x84, 0xFF)),
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(4, 0, 0, 0),
                    Child = new TextBlock
                    {
                        Text = g.WindowHandles.Count.ToString(),
                        FontSize = 9.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White
                    }
                };
                DockPanel.SetDock(countPill, System.Windows.Controls.Dock.Right);
                dock.Children.Add(countPill);
            }

            if (!string.IsNullOrWhiteSpace(g.ExecutablePath))
            {
                var bmp = SharedIconCache.GetOrExtract(g.ExecutablePath, 64);
                if (bmp is not null)
                {
                    var img = new Image
                    {
                        Source = bmp,
                        Width = 28,
                        Height = 28,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 8, 0)
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    DockPanel.SetDock(img, System.Windows.Controls.Dock.Left);
                    dock.Children.Add(img);
                }
            }

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(new TextBlock
            {
                Text = g.AppName,
                FontSize = 11.8,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = fg,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            texts.Children.Add(new TextBlock
            {
                Text = g.PrimaryTitle,
                FontSize = 10,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = subtle,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 2, 0, 0)
            });
            dock.Children.Add(texts);

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = cardBg,
                BorderBrush = g.IsFlashing ? Freeze(Color.FromRgb(0xFF, 0x45, 0x3A)) : cardBorder,
                BorderThickness = new Thickness(g.IsFlashing ? 1.4 : 0.9),
                Padding = new Thickness(10, 9, 10, 9),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                ToolTip = $"{g.AppName}（点击切换工作区，Shift+点击加入当前台前）",
                Child = dock
            };
            card.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 14,
                ShadowDepth = 3,
                Opacity = 0.25,
                Color = Colors.Black
            };

            card.MouseEnter += (_, _) => card.Background = cardHover;
            card.MouseLeave += (_, _) => card.Background = cardBg;

            var groupCopy = g;
            card.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                bool keepCurrent = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                SwitchToGroup(groupCopy, keepCurrent);
            };

            GroupsStack.Children.Add(card);
        }

        if (!IsVisible) Show();
        UpdateLayout();
        Reposition();
    }

    private void SwitchToGroup(StageAppGroup targetGroup, bool keepCurrentStage)
    {
        if (!keepCurrentStage && _lastForegroundHwnd != 0)
        {
            var fgInfo = System.Linq.Enumerable.FirstOrDefault(_lastWindows, w => w.Hwnd == _lastForegroundHwnd);
            string? fgKey = fgInfo is not null ? StageManagerCoordinator.ResolveGroupKey(fgInfo) : null;
            if (!string.IsNullOrEmpty(fgKey) && !string.Equals(fgKey, targetGroup.GroupKey, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var w in _lastWindows)
                {
                    if (string.Equals(StageManagerCoordinator.ResolveGroupKey(w), fgKey, StringComparison.OrdinalIgnoreCase)
                        && !w.IsMinimized)
                    {
                        ShowWindow(w.Hwnd, SW_MINIMIZE);
                    }
                }
            }
        }

        // Restore all windows of the chosen app group, activating the primary one last so it has focus
        for (int i = targetGroup.WindowHandles.Count - 1; i >= 0; i--)
        {
            WindowTracker.ActivateWindow(targetGroup.WindowHandles[i]);
        }
    }

    private void Reposition()
    {
        double monLeft = _monitor.Bounds.Left / _monitor.DpiScale;
        double monTop = _monitor.Bounds.Top / _monitor.DpiScale;
        double monH = _monitor.Bounds.Height / _monitor.DpiScale;

        double h = ActualHeight > 40 ? ActualHeight : 260;
        Left = monLeft + 4;
        Top = Math.Max(monTop + 40, monTop + (monH - h) * 0.45);
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);
}
