using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Dock;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Authentic macOS Stage Manager / Atrium Desktop left-edge live miniature window strip.
/// Renders stacked rounded window preview cards with overlapping bottom-left app icon badges,
/// captured asynchronously off the UI thread with short-lived caching (0 bytes when disabled).
/// </summary>
public partial class StageManagerWindow : Window
{
    private const int SW_MINIMIZE = 6;

    private readonly Dictionary<nint, (BitmapSource Thumb, long CapturedMs)> _thumbCache = new();
    private MonitorContext _monitor;
    private bool _isDarkMode;
    private nint _lastForegroundHwnd;
    private IReadOnlyList<WindowInfo> _lastWindows = [];
    private string _lastSignature = string.Empty;
    private int _renderVersion;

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

        Closed += (_, _) => _thumbCache.Clear();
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

        var groups = StageManagerCoordinator.BuildSideGroups(windows, foregroundHwnd, maxGroups: 4);
        string sig = string.Join("|", groups.Select(g => $"{g.GroupKey}:{g.WindowHandles.Count}:{(g.IsFlashing ? 1 : 0)}"));
        if (string.Equals(sig, _lastSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastSignature = sig;

        // Prune dead handles from thumbnail cache
        var liveHwnds = new HashSet<nint>(windows.Select(w => w.Hwnd));
        foreach (var dead in _thumbCache.Keys.Where(h => !liveHwnds.Contains(h)).ToList())
        {
            _thumbCache.Remove(dead);
        }

        if (groups.Count == 0)
        {
            GroupsStack.Children.Clear();
            if (IsVisible) Hide();
            return;
        }

        int ver = ++_renderVersion;
        RenderGroupCards(groups);

        // Capture fresh window thumbnails asynchronously off the UI thread so Stage Manager stays 120fps smooth
        _ = Task.Run(() =>
        {
            long now = Environment.TickCount64;
            bool anyNew = false;
            var captured = new List<(nint Hwnd, BitmapSource Thumb)>();

            foreach (var g in groups)
            {
                if (g.WindowHandles.Count == 0) continue;
                nint leadHwnd = g.WindowHandles[0];
                lock (_thumbCache)
                {
                    if (_thumbCache.TryGetValue(leadHwnd, out var cached) && (now - cached.CapturedMs) < 6000)
                    {
                        continue;
                    }
                }

                var snap = WindowThumbnailCapturer.CaptureThumbnail(leadHwnd, targetWidth: 224, targetHeight: 136);
                if (snap is not null)
                {
                    captured.Add((leadHwnd, snap));
                    anyNew = true;
                }
            }

            if (anyNew)
            {
                lock (_thumbCache)
                {
                    long ts = Environment.TickCount64;
                    foreach (var (h, t) in captured) _thumbCache[h] = (t, ts);
                }

                Dispatcher.BeginInvoke(() =>
                {
                    if (ver == _renderVersion && IsVisible)
                    {
                        RenderGroupCards(groups);
                    }
                });
            }
        });
    }

    private void RenderGroupCards(IReadOnlyList<StageAppGroup> groups)
    {
        GroupsStack.Children.Clear();

        var frameBg = new LinearGradientBrush(
            _isDarkMode ? Color.FromArgb(0xCC, 0x26, 0x2A, 0x36) : Color.FromArgb(0xDC, 0xF8, 0xFA, 0xFF),
            _isDarkMode ? Color.FromArgb(0xBC, 0x18, 0x1B, 0x25) : Color.FromArgb(0xCC, 0xE6, 0xEC, 0xF5),
            90);
        frameBg.Freeze();
        var stackBackBg = Freeze(_isDarkMode ? Color.FromArgb(0x90, 0x1C, 0x20, 0x2C) : Color.FromArgb(0xA8, 0xE2, 0xE8, 0xF2));
        var cardBorder = Freeze(_isDarkMode ? Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x40, 0x00, 0x00, 0x00));
        var flashBorder = Freeze(Color.FromRgb(0xFF, 0x45, 0x3A));
        var badgeHalo = Freeze(_isDarkMode ? Color.FromArgb(0xEE, 0x26, 0x2A, 0x36) : Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF));
        var captionBg = Freeze(_isDarkMode ? Color.FromArgb(0xB8, 0x12, 0x14, 0x1C) : Color.FromArgb(0xD4, 0xFF, 0xFF, 0xFF));
        var fg = Freeze(_isDarkMode ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));

        foreach (var g in groups)
        {
            BitmapSource? thumb = null;
            if (g.WindowHandles.Count > 0)
            {
                lock (_thumbCache)
                {
                    if (_thumbCache.TryGetValue(g.WindowHandles[0], out var cached))
                    {
                        thumb = cached.Thumb;
                    }
                }
            }

            BitmapSource? iconBmp = !string.IsNullOrWhiteSpace(g.ExecutablePath)
                ? SharedIconCache.GetOrExtract(g.ExecutablePath, 64)
                : null;

            var slotRoot = new Grid
            {
                Width = 164,
                Height = 104,
                Margin = new Thickness(0, 0, 0, 12),
                Cursor = Cursors.Hand,
                ToolTip = $"{g.AppName} — {g.PrimaryTitle}\n点击切换工作区 · Shift+点击并入当前台前"
            };

            // Stacked shadow back-card when app has 2+ windows (authentic macOS Stage Manager pile!)
            if (g.WindowHandles.Count > 1)
            {
                var backCard = new Border
                {
                    Width = 148,
                    Height = 86,
                    CornerRadius = new CornerRadius(11),
                    Background = stackBackBg,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(0.8),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 0, 2, 0)
                };
                slotRoot.Children.Add(backCard);
            }

            // Shadow layer ONLY (sibling of content so text & thumbnails stay razor-sharp!)
            var shadowHost = new Border
            {
                Width = 154,
                Height = 92,
                CornerRadius = new CornerRadius(12),
                Background = frameBg,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4, 0, 0, 4)
            };
            shadowHost.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 4,
                Opacity = 0.34,
                Color = Colors.Black
            };
            slotRoot.Children.Add(shadowHost);

            // Miniature window preview card
            var previewGrid = new Grid();
            if (thumb is not null)
            {
                var img = new Image
                {
                    Source = thumb,
                    Stretch = Stretch.UniformToFill
                };
                RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                previewGrid.Children.Add(img);
            }
            else if (iconBmp is not null)
            {
                var centerIcon = new Image
                {
                    Source = iconBmp,
                    Width = 38,
                    Height = 38,
                    Stretch = Stretch.Uniform,
                    Opacity = 0.85,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(centerIcon, BitmapScalingMode.HighQuality);
                previewGrid.Children.Add(centerIcon);
            }

            // Bottom subtle glass app-name pill
            var captionPill = new Border
            {
                Background = captionBg,
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(7, 2, 7, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(34, 0, 6, 6),
                Child = new TextBlock
                {
                    Text = g.WindowHandles.Count > 1 ? $"{g.AppName} ({g.WindowHandles.Count})" : g.AppName,
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                    Foreground = fg,
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            previewGrid.Children.Add(captionPill);

            var previewClipBorder = new Border
            {
                Width = 154,
                Height = 92,
                CornerRadius = new CornerRadius(12),
                BorderBrush = g.IsFlashing ? flashBorder : cardBorder,
                BorderThickness = new Thickness(g.IsFlashing ? 1.6 : 1.0),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4, 0, 0, 4),
                Child = previewGrid
            };
            slotRoot.Children.Add(previewClipBorder);

            // Signature macOS overlapping bottom-left App Icon badge
            if (iconBmp is not null)
            {
                var badgeIcon = new Image
                {
                    Source = iconBmp,
                    Width = 24,
                    Height = 24,
                    Stretch = Stretch.Uniform
                };
                RenderOptions.SetBitmapScalingMode(badgeIcon, BitmapScalingMode.HighQuality);

                var badge = new Border
                {
                    Width = 30,
                    Height = 30,
                    CornerRadius = new CornerRadius(8),
                    Background = badgeHalo,
                    BorderBrush = cardBorder,
                    BorderThickness = new Thickness(0.8),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, 0, 0),
                    Child = badgeIcon
                };
                slotRoot.Children.Add(badge);
            }

            // Smooth hover lift transform (GPU-only, zero layout pass!)
            var scale = new ScaleTransform(1.0, 1.0);
            slotRoot.RenderTransformOrigin = new Point(0.5, 0.5);
            slotRoot.RenderTransform = scale;
            slotRoot.MouseEnter += (_, _) =>
            {
                scale.ScaleX = 1.045;
                scale.ScaleY = 1.045;
                previewClipBorder.BorderBrush = Freeze(Color.FromRgb(0x0A, 0x84, 0xFF));
            };
            slotRoot.MouseLeave += (_, _) =>
            {
                scale.ScaleX = 1.0;
                scale.ScaleY = 1.0;
                previewClipBorder.BorderBrush = g.IsFlashing ? flashBorder : cardBorder;
            };

            var groupCopy = g;
            slotRoot.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                bool keepCurrent = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
                SwitchToGroup(groupCopy, keepCurrent);
            };

            GroupsStack.Children.Add(slotRoot);
        }

        if (!IsVisible) Show();
        UpdateLayout();
        Reposition();
    }

    private void SwitchToGroup(StageAppGroup targetGroup, bool keepCurrentStage)
    {
        if (!keepCurrentStage && _lastForegroundHwnd != 0)
        {
            var fgInfo = _lastWindows.FirstOrDefault(w => w.Hwnd == _lastForegroundHwnd);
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

        double h = ActualHeight > 40 ? ActualHeight : 320;
        Left = Math.Round(monLeft + 4);
        Top = Math.Round(Math.Max(monTop + 40, monTop + (monH - h) * 0.44));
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
