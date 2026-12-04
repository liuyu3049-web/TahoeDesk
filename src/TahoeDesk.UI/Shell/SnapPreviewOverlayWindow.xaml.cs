using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Shell;

/// <summary>
/// Brief click-through macOS Sequoia Liquid Glass frame flash confirming a Window Tiling snap target.
/// </summary>
public partial class SnapPreviewOverlayWindow : Window
{
    private readonly DispatcherTimer _hideTimer;

    public SnapPreviewOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
            WindowInteropHelperEx.MakeClickThrough(hwnd);
        };
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer.Stop();
            Hide();
        };
    }

    public void FlashRect(ScreenRect targetPx, double dpiScale)
    {
        double scale = Math.Max(0.5, dpiScale);
        Left = targetPx.Left / scale;
        Top = targetPx.Top / scale;
        Width = Math.Max(40, targetPx.Width / scale);
        Height = Math.Max(40, targetPx.Height / scale);

        _hideTimer.Stop();
        if (!IsVisible) Show();

        PreviewFrame.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            From = 0.85,
            To = 0.0,
            Duration = TimeSpan.FromMilliseconds(240),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
        _hideTimer.Start();
    }
}
