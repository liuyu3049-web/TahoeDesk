using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.MenuBar;

public partial class ForceQuitWindow : Window
{
    private sealed record AppEntry(uint ProcessId, string DisplayText);

    private readonly IWindowTracker _tracker;

    public ForceQuitWindow(IWindowTracker tracker, DxgiBackdropSampler? sampler, GlassOpacityPreset preset, bool isDarkMode)
    {
        _ = sampler;
        InitializeComponent();
        _tracker = tracker;
        RootBackdropGrid.Background = WindowInteropHelperEx.BuildAcrylicTintBrush(isDarkMode, preset, GlassTintStyle.Clear);

        static System.Windows.Media.SolidColorBrush Frozen(System.Windows.Media.Color c) { var b = new System.Windows.Media.SolidColorBrush(c); b.Freeze(); return b; }
        Resources["FqFgBrush"] = Frozen(isDarkMode ? System.Windows.Media.Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF) : System.Windows.Media.Color.FromArgb(0xF0, 0x12, 0x14, 0x1A));
        Resources["FqBtnBgBrush"] = Frozen(isDarkMode ? System.Windows.Media.Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : System.Windows.Media.Color.FromArgb(0x18, 0x00, 0x00, 0x00));
        Resources["FqListBgBrush"] = Frozen(isDarkMode ? System.Windows.Media.Color.FromArgb(0x22, 0x00, 0x00, 0x00) : System.Windows.Media.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

        RefreshList();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(hwnd, isDarkMode, preset, GlassTintStyle.Clear);
        };
        MouseLeftButtonDown += (_, _) => { try { DragMove(); } catch { } };
    }

    private void RefreshList()
    {
        var items = _tracker.GetTopLevelWindows()
            .GroupBy(w => w.ProcessId)
            .Select(g => new AppEntry(g.Key, $"{g.First().AppDisplayName} (PID {g.Key})"))
            .OrderBy(a => a.DisplayText, StringComparer.OrdinalIgnoreCase)
            .ToList();
        AppsList.ItemsSource = items;
    }

    private void OnForceQuitClick(object sender, RoutedEventArgs e)
    {
        if (AppsList.SelectedItem is not AppEntry entry) return;
        try
        {
            using var proc = Process.GetProcessById((int)entry.ProcessId);
            proc.Kill(entireProcessTree: false);
        }
        catch { }

        RefreshList();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
