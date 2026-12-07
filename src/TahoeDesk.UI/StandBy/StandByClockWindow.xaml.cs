using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.SystemControl;

namespace TahoeDesk.UI.StandBy;

public partial class StandByClockWindow : Window
{
    private readonly MediaSessionService _mediaService = new();
    private readonly DispatcherTimer _clockTimer;
    private Point? _initialMousePos;
    private long _shownAtMs;

    public StandByClockWindow()
    {
        InitializeComponent();
        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) =>
        {
            UpdateClockText();
            if (DateTime.Now.Second % 4 == 0) _ = RefreshNowPlayingAsync();
        };
    }

    public void ShowOnMonitor(MonitorContext monitor)
    {
        double scale = Math.Max(0.5, monitor.DpiScale);
        Left = monitor.Bounds.Left / scale;
        Top = monitor.Bounds.Top / scale;
        Width = monitor.WidthDip;
        Height = monitor.HeightDip;

        // Scale typography proportionally to monitor height for true full-screen Apple StandBy presence
        BigTimeText.FontSize = Math.Clamp(Height * 0.36, 260, 480);
        DateLineText.FontSize = Math.Clamp(Height * 0.052, 34, 62);
        SecondsLineText.FontSize = Math.Clamp(Height * 0.036, 22, 42);

        _initialMousePos = null;
        _shownAtMs = Environment.TickCount64;
        UpdateClockText();
        _ = RefreshNowPlayingAsync();
        _clockTimer.Start();

        Opacity = 0;
        if (!IsVisible) Show();
        Activate();
        Focus();

        BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(320),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    public void Dismiss()
    {
        _clockTimer.Stop();
        if (IsVisible) Hide();
    }

    private void UpdateClockText()
    {
        var now = DateTime.Now;
        string wk = now.DayOfWeek switch
        {
            DayOfWeek.Monday => "星期一",
            DayOfWeek.Tuesday => "星期二",
            DayOfWeek.Wednesday => "星期三",
            DayOfWeek.Thursday => "星期四",
            DayOfWeek.Friday => "星期五",
            DayOfWeek.Saturday => "星期六",
            _ => "星期日"
        };
        DateLineText.Text = $"{now.Month}月{now.Day}日 · {wk}";
        BigTimeText.Text = now.ToString("HH:mm");
        SecondsLineText.Text = now.ToString("ss");
    }

    private async Task RefreshNowPlayingAsync()
    {
        if (!IsVisible) return;
        var info = await _mediaService.GetCurrentMediaAsync().ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            if (info.HasMedia && info.IsPlaying)
            {
                NowPlayingText.Text = string.IsNullOrWhiteSpace(info.Artist) ? info.Title : $"{info.Title} · {info.Artist}";
                NowPlayingPill.Visibility = Visibility.Visible;
            }
            else
            {
                NowPlayingPill.Visibility = Visibility.Collapsed;
            }
        });
    }

    private void OnAnyInputDismiss(object sender, KeyEventArgs e)
    {
        if (Environment.TickCount64 - _shownAtMs < 350) return;
        e.Handled = true;
        Dismiss();
    }

    private void OnMouseDownDismiss(object sender, MouseButtonEventArgs e)
    {
        if (Environment.TickCount64 - _shownAtMs < 350) return;
        Dismiss();
    }

    private void OnMouseMoveDismiss(object sender, MouseEventArgs e)
    {
        if (Environment.TickCount64 - _shownAtMs < 500) return;
        var pos = e.GetPosition(this);
        if (_initialMousePos is null)
        {
            _initialMousePos = pos;
            return;
        }

        double dist = Math.Abs(pos.X - _initialMousePos.Value.X) + Math.Abs(pos.Y - _initialMousePos.Value.Y);
        if (dist > 22)
        {
            Dismiss();
        }
    }
}
