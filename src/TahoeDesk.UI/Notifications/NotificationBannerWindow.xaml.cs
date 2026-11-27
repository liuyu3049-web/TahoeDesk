using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Notifications;

public partial class NotificationBannerWindow : Window
{
    private readonly DispatcherTimer _autoHideTimer;
    private string? _activeAppKey;
    private string? _activeExePath;
    private nint _activeHwnd;
    private int _durationSeconds = 5;
    private bool _isPointerInside;
    private bool _isDarkMode = true;

    public NotificationBannerWindow()
    {
        InitializeComponent();

        _autoHideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(4500) };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_isPointerInside)
            {
                DismissAnimated();
            }
        };

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
        };
    }

    public event Action<string?, nint>? BannerClicked;

    public string? ActiveAppKey => IsVisible ? _activeAppKey : null;

    public void ApplyTheme(bool isDarkMode)
    {
        _isDarkMode = isDarkMode;

        static SolidColorBrush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        var bg = new LinearGradientBrush(
            isDarkMode ? Color.FromArgb(0xDC, 0x24, 0x27, 0x33) : Color.FromArgb(0xE8, 0xFA, 0xFB, 0xFF),
            isDarkMode ? Color.FromArgb(0xCE, 0x1A, 0x1C, 0x26) : Color.FromArgb(0xDC, 0xEC, 0xF0, 0xF8),
            90);
        bg.Freeze();

        CardBorder.Background = bg;
        CardBorder.BorderBrush = Frozen(isDarkMode ? Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x36, 0x00, 0x00, 0x00));
        AppNameText.Foreground = Frozen(isDarkMode ? Color.FromArgb(0xFA, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF2, 0x11, 0x13, 0x18));
        BodyText.Foreground = Frozen(isDarkMode ? Color.FromArgb(0xCC, 0xEB, 0xEE, 0xF6) : Color.FromArgb(0xB8, 0x26, 0x29, 0x33));
        TimeLabel.Foreground = Frozen(isDarkMode ? Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x7A, 0x11, 0x13, 0x18));
    }

    public void ShowBanner(
        MonitorContext monitor,
        double menuBarHeightDip,
        bool isDarkMode,
        string appKey,
        string appName,
        string subtitle,
        BitmapSource? icon,
        string? exePath,
        nint hwnd,
        int durationSeconds = 5)
    {
        if (durationSeconds == 0) return;

        _activeAppKey = appKey;
        _activeExePath = exePath;
        _activeHwnd = hwnd;
        _durationSeconds = durationSeconds;

        ApplyTheme(isDarkMode);
        AppNameText.Text = appName;
        BodyText.Text = subtitle;
        AppIconImage.Source = icon;

        double rightEdgeDip = monitor.Bounds.Right / monitor.DpiScale;
        double topEdgeDip = monitor.Bounds.Top / monitor.DpiScale;
        Left = rightEdgeDip - Width - 10;
        Top = topEdgeDip + menuBarHeightDip + 8;

        _autoHideTimer.Stop();
        DismissButton.Opacity = 0;

        bool wasVisible = IsVisible;
        if (!wasVisible)
        {
            SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
            SlideTransform.X = 360;
            Opacity = 0;
            Show();
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(220);
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(wasVisible ? SlideTransform.X : 360, 0, dur) { EasingFunction = ease });
        BeginAnimation(OpacityProperty, new DoubleAnimation(wasVisible ? Opacity : 0, 1.0, dur) { EasingFunction = ease });

        if (_durationSeconds > 0)
        {
            _autoHideTimer.Interval = TimeSpan.FromSeconds(_durationSeconds);
            _autoHideTimer.Start();
        }
    }

    public void DismissIfAppMatches(string? appKey)
    {
        if (!IsVisible || string.IsNullOrWhiteSpace(appKey) || string.IsNullOrWhiteSpace(_activeAppKey)) return;
        if (string.Equals(_activeAppKey, appKey, StringComparison.OrdinalIgnoreCase))
        {
            DismissAnimated();
        }
    }

    public void DismissAnimated()
    {
        _autoHideTimer.Stop();
        if (!IsVisible) return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(180);
        var slideOut = new DoubleAnimation(SlideTransform.X, 360, dur) { EasingFunction = ease };
        slideOut.Completed += (_, _) =>
        {
            if (SlideTransform.X >= 300)
            {
                Hide();
                AppIconImage.Source = null;
                _activeAppKey = null;
            }
        };
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, slideOut);
        BeginAnimation(OpacityProperty, new DoubleAnimation(Opacity, 0.0, dur) { EasingFunction = ease });
    }

    private void OnBannerMouseEnter(object sender, MouseEventArgs e)
    {
        _isPointerInside = true;
        _autoHideTimer.Stop();
        DismissButton.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(120)));
    }

    private void OnBannerMouseLeave(object sender, MouseEventArgs e)
    {
        _isPointerInside = false;
        DismissButton.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(140)));
        if (IsVisible && _durationSeconds > 0)
        {
            _autoHideTimer.Interval = TimeSpan.FromMilliseconds(Math.Min(2500, _durationSeconds * 1000));
            _autoHideTimer.Start();
        }
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        string? exe = _activeExePath;
        nint hwnd = _activeHwnd;
        DismissAnimated();
        BannerClicked?.Invoke(exe, hwnd);
    }

    private void OnDismissClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DismissAnimated();
    }
}
