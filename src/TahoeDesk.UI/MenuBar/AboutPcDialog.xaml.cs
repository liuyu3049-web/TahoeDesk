using System;
using System.Windows;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.MenuBar;

public partial class AboutPcDialog : Window
{
    public AboutPcDialog(DxgiBackdropSampler? sampler, GlassOpacityPreset preset, bool isDarkMode)
    {
        _ = sampler;
        InitializeComponent();
        RootBackdropGrid.Background = WindowInteropHelperEx.BuildAcrylicTintBrush(isDarkMode, preset, GlassTintStyle.Clear);
        ApplyTheme(isDarkMode);

        var info = SystemHardwareInfoProvider.Collect();
        MachineNameText.Text = info.MachineName;
        SubtitleText.Text = $"{info.ShellVersion} · macOS Tahoe 液态玻璃桌面";

        OsVersionText.Text = info.OsEdition;
        OsVersionText.ToolTip = info.OsEdition;
        CpuText.Text = info.CpuSummary;
        CpuText.ToolTip = info.CpuSummary;
        GpuText.Text = info.GpuSummary;
        GpuText.ToolTip = info.GpuSummary;
        MemoryText.Text = info.MemorySummary;
        DisplayText.Text = info.DisplaySummary;
        DisplayText.ToolTip = info.DisplaySummary;
        StorageText.Text = info.StorageSummary;
        UptimeText.Text = info.UptimeSummary;
        ShellVersionText.Text = info.ShellVersion;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(hwnd, isDarkMode, preset, GlassTintStyle.Clear);
        };
        MouseLeftButtonDown += (_, _) =>
        {
            try { DragMove(); } catch { }
        };
    }

    private void ApplyTheme(bool isDarkMode)
    {
        static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        Resources["AboutFgBrush"] = Frozen(isDarkMode ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x14, 0x1A));
        Resources["AboutSubtleBrush"] = Frozen(isDarkMode ? Color.FromArgb(0xA6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x96, 0x12, 0x14, 0x1A));
        Resources["AboutCardBgBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF));
        Resources["AboutCardBorderBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0x00, 0x00, 0x00));
        Resources["AboutBtnBgBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x20, 0x00, 0x00, 0x00));
        Resources["AboutBtnHoverBrush"] = Frozen(isDarkMode ? Color.FromArgb(0x4C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x32, 0x00, 0x00, 0x00));
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
