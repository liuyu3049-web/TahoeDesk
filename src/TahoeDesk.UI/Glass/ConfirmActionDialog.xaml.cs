using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.UI.Glass;

public partial class ConfirmActionDialog : Window
{
    public ConfirmActionDialog(
        string title,
        string message,
        string confirmLabel,
        bool isDarkMode,
        MonitorContext monitor)
    {
        InitializeComponent();
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmBtn.Content = confirmLabel;

        ApplyTheme(isDarkMode);
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyNativeAcrylicGlass(hwnd, isDarkMode, GlassOpacityPreset.Clear, GlassTintStyle.Clear);
        };

        Loaded += (_, _) =>
        {
            double monL = monitor.Bounds.Left / monitor.DpiScale;
            double monT = monitor.Bounds.Top / monitor.DpiScale;
            Left = monL + (monitor.WidthDip - ActualWidth) * 0.5;
            Top = monT + (monitor.HeightDip - ActualHeight) * 0.44;
            Activate();
        };
    }

    private void ApplyTheme(bool isDarkMode)
    {
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        ShellCard.Background = WindowInteropHelperEx.BuildAcrylicTintBrush(isDarkMode, GlassOpacityPreset.Clear, GlassTintStyle.Clear);
        Resources["ConfirmFgBrush"] = Freeze(
            isDarkMode ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF2, 0x12, 0x13, 0x18));
        Resources["ConfirmSubtleBrush"] = Freeze(
            isDarkMode ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xA4, 0x18, 0x1A, 0x22));
        Resources["ConfirmCancelBgBrush"] = Freeze(
            isDarkMode ? Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x1C, 0x00, 0x00, 0x00));
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnDialogKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
        }
    }
}
