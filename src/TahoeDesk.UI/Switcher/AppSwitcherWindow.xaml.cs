using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Switcher;

/// <summary>
/// macOS Cmd+Tab-style centered Liquid Glass Application Switcher (optional Alt+Tab replacement).
/// Supports Tab / Shift+Tab cycling, mouse click selection, Q to close selected app, H to hide, Esc to cancel.
/// </summary>
public partial class AppSwitcherWindow : Window
{
    private sealed record SwitcherAppGroup(
        string GroupKey,
        string AppName,
        string ExecutablePath,
        string PrimaryTitle,
        IReadOnlyList<nint> WindowHandles,
        bool IsFlashing);

    private const uint WM_CLOSE = 0x0010;
    private const int SW_MINIMIZE = 6;

    private readonly List<SwitcherAppGroup> _items = [];
    private readonly List<Border> _tiles = [];
    private int _selectedIndex;
    private bool _isDarkMode = true;
    private Brush _selectedBg = Brushes.Transparent;

    public AppSwitcherWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
        };
    }

    public bool IsSwitcherActive => IsVisible && _items.Count > 0;

    public void StepSwitcher(MonitorContext monitor, IReadOnlyList<WindowInfo> windows, bool reverse, bool isDarkMode)
    {
        if (!IsVisible)
        {
            _isDarkMode = isDarkMode;
            ApplyTheme(isDarkMode);
            BuildItems(windows);
            if (_items.Count == 0) return;

            // Default select index 1 (previous app) if 2+ apps open, matching macOS Cmd+Tab
            _selectedIndex = _items.Count > 1 ? (reverse ? _items.Count - 1 : 1) : 0;
            RebuildVisuals();

            Show();
            UpdateLayout();
            CenterOnMonitor(monitor);
            HighlightSelected();
            return;
        }

        if (_items.Count == 0) return;
        _selectedIndex = (_selectedIndex + (reverse ? -1 : 1) + _items.Count) % _items.Count;
        HighlightSelected();
    }

    public void CommitSelection()
    {
        if (!IsVisible) return;
        SwitcherAppGroup? chosen = (_selectedIndex >= 0 && _selectedIndex < _items.Count) ? _items[_selectedIndex] : null;
        Hide();
        if (chosen is not null && chosen.WindowHandles.Count > 0)
        {
            WindowTracker.ActivateWindow(chosen.WindowHandles[0]);
        }
    }

    public void CancelSwitcher()
    {
        if (IsVisible) Hide();
    }

    public void HandleQuickKey(char key)
    {
        if (!IsVisible || _selectedIndex < 0 || _selectedIndex >= _items.Count) return;
        var chosen = _items[_selectedIndex];
        char upper = char.ToUpperInvariant(key);

        if (upper == 'Q')
        {
            foreach (nint h in chosen.WindowHandles) PostMessageW(h, WM_CLOSE, 0, 0);
            _items.RemoveAt(_selectedIndex);
            if (_items.Count == 0)
            {
                Hide();
                return;
            }
            _selectedIndex = Math.Min(_selectedIndex, _items.Count - 1);
            RebuildVisuals();
            HighlightSelected();
        }
        else if (upper == 'H')
        {
            foreach (nint h in chosen.WindowHandles) ShowWindow(h, SW_MINIMIZE);
        }
    }

    private void BuildItems(IReadOnlyList<WindowInfo> windows)
    {
        _items.Clear();
        var seen = new Dictionary<string, List<WindowInfo>>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var w in windows)
        {
            string key = ResolveGroupKey(w);
            if (!seen.TryGetValue(key, out var list))
            {
                list = [];
                seen[key] = list;
                order.Add(key);
            }
            list.Add(w);
        }

        foreach (string key in order.Take(12))
        {
            var wins = seen[key];
            var lead = wins[0];
            string appName = string.IsNullOrWhiteSpace(lead.AppDisplayName) ? lead.Title : lead.AppDisplayName;
            _items.Add(new SwitcherAppGroup(
                key,
                appName,
                lead.ExecutablePath,
                lead.Title,
                wins.Select(x => x.Hwnd).ToList(),
                wins.Any(x => x.IsFlashing)));
        }
    }

    private static string ResolveGroupKey(WindowInfo win)
    {
        if (!string.IsNullOrWhiteSpace(win.ExecutablePath)) return win.ExecutablePath.Trim();
        if (!string.IsNullOrWhiteSpace(win.AppDisplayName)) return win.AppDisplayName.Trim();
        return $"hwnd:{win.Hwnd}";
    }

    private void RebuildVisuals()
    {
        IconsRow.Children.Clear();
        _tiles.Clear();

        for (int i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var grid = new Grid { Width = 64, Height = 64 };

            if (!string.IsNullOrWhiteSpace(item.ExecutablePath))
            {
                var bmp = SharedIconCache.GetOrExtract(item.ExecutablePath, 96);
                if (bmp is not null)
                {
                    var img = new Image
                    {
                        Source = bmp,
                        Width = 54,
                        Height = 54,
                        Stretch = Stretch.Uniform,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    grid.Children.Add(img);
                }
            }

            if (item.IsFlashing)
            {
                grid.Children.Add(new Ellipse
                {
                    Width = 11,
                    Height = 11,
                    Fill = Brushes.OrangeRed,
                    Stroke = Brushes.White,
                    StrokeThickness = 1.4,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 3, 3, 0)
                });
            }

            var tile = new Border
            {
                Width = 78,
                Height = 78,
                CornerRadius = new CornerRadius(18),
                Margin = new Thickness(4, 0, 4, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = grid
            };

            int idxCopy = i;
            tile.MouseEnter += (_, _) =>
            {
                _selectedIndex = idxCopy;
                HighlightSelected();
            };
            tile.MouseLeftButtonUp += (_, _) =>
            {
                _selectedIndex = idxCopy;
                CommitSelection();
            };

            _tiles.Add(tile);
            IconsRow.Children.Add(tile);
        }
    }

    private void HighlightSelected()
    {
        for (int i = 0; i < _tiles.Count; i++)
        {
            _tiles[i].Background = i == _selectedIndex ? _selectedBg : Brushes.Transparent;
        }
        if (_selectedIndex >= 0 && _selectedIndex < _items.Count)
        {
            SelectedAppName.Text = _items[_selectedIndex].AppName;
        }
    }

    private void CenterOnMonitor(MonitorContext monitor)
    {
        double monLeft = monitor.Bounds.Left / monitor.DpiScale;
        double monTop = monitor.Bounds.Top / monitor.DpiScale;
        double monW = monitor.Bounds.Width / monitor.DpiScale;
        double monH = monitor.Bounds.Height / monitor.DpiScale;

        Left = monLeft + (monW - ActualWidth) * 0.5;
        Top = monTop + (monH - ActualHeight) * 0.44;
    }

    private void ApplyTheme(bool isDark)
    {
        var bg = new LinearGradientBrush(
            isDark ? Color.FromArgb(0xDC, 0x22, 0x25, 0x30) : Color.FromArgb(0xEC, 0xF8, 0xFA, 0xFF),
            isDark ? Color.FromArgb(0xD0, 0x16, 0x18, 0x22) : Color.FromArgb(0xE0, 0xE8, 0xEE, 0xF7),
            90);
        bg.Freeze();
        PillCard.Background = bg;
        PillCard.BorderBrush = Freeze(isDark ? Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x36, 0x00, 0x00, 0x00));
        SelectedAppName.Foreground = Freeze(isDark ? Color.FromArgb(0xF8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        HintText.Foreground = Freeze(isDark ? Color.FromArgb(0xA8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8A, 0x12, 0x13, 0x18));
        _selectedBg = Freeze(isDark ? Color.FromArgb(0x3E, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x28, 0x00, 0x00, 0x00));
    }

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);
}
