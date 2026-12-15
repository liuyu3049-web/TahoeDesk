using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Notifications;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Notifications;

/// <summary>
/// Authentic macOS right-side slide-out Notification Center Drawer combining
/// live/historical notification cards (from wpndatabase.db &amp; IM alerts) with an embedded calendar.
/// </summary>
public partial class NotificationCenterWindow : Window
{
    private readonly NotificationHistoryStore _store;
    private readonly DxgiBackdropSampler? _sampler;
    private readonly OutsideClickDismissHook _dismissHook;
    private DateTime _displayMonth = new(DateTime.Now.Year, DateTime.Now.Month, 1);
    private GlassOpacityPreset _preset = GlassOpacityPreset.Clear;
    private bool _isDarkMode = true;
    private bool _isDismissing;
    private nint _ownerMenuBarHwnd;

    public bool IsDrawerOpen => IsVisible && !_isDismissing;

    public NotificationCenterWindow(NotificationHistoryStore store, DxgiBackdropSampler? sampler = null)
    {
        _store = store;
        _sampler = sampler;
        InitializeComponent();
        if (_sampler is not null)
        {
            GlassSurface.AttachSampler(_sampler);
        }

        _dismissHook = new OutsideClickDismissHook(
            CollectOpenHwnds,
            () => Dispatcher.BeginInvoke(DismissAnimated));

        _store.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            if (IsVisible) RebuildNotificationsList();
        });

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(hwnd);
        };
    }

    public event Action<string?, nint>? NotificationClicked;

    private IEnumerable<nint> CollectOpenHwnds()
    {
        if (_ownerMenuBarHwnd != 0) yield return _ownerMenuBarHwnd;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0) yield return hwnd;
    }

    public void ToggleOnMonitor(MonitorContext monitor, double menuBarHeightDip, nint ownerMenuBarHwnd, bool isDarkMode, GlassOpacityPreset preset = GlassOpacityPreset.Clear)
    {
        if (IsVisible && !_isDismissing)
        {
            DismissAnimated();
            return;
        }

        _isDismissing = false;
        _ownerMenuBarHwnd = ownerMenuBarHwnd;
        _isDarkMode = isDarkMode;
        _preset = preset;
        _sampler?.CaptureLivePopupBackdrop(monitor.Bounds);
        ApplyTheme(isDarkMode, preset);
        RebuildNotificationsList();
        RebuildCalendarGrid();

        double rightDip = monitor.Bounds.Right / monitor.DpiScale;
        double topDip = monitor.Bounds.Top / monitor.DpiScale;
        double heightDip = monitor.Bounds.Height / monitor.DpiScale;

        Left = Math.Round(rightDip - Width);
        Top = Math.Round(topDip + menuBarHeightDip - 4);
        MaxHeight = Math.Max(420, heightDip - menuBarHeightDip - 80);
        NotificationsScroll.MaxHeight = Math.Max(180, MaxHeight - 295);

        SlideTransform.BeginAnimation(TranslateTransform.XProperty, null);
        BeginAnimation(OpacityProperty, null);
        SlideTransform.X = 360;
        Opacity = 0;

        Show();
        GlassSurface.NotifyMoved();
        Activate();
        _dismissHook.Start();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(360, 0, TimeSpan.FromMilliseconds(220)) { EasingFunction = ease });
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    public void DismissAnimated()
    {
        _dismissHook.Stop();
        if (!IsVisible || _isDismissing) return;
        _isDismissing = true;

        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var slide = new DoubleAnimation(SlideTransform.X, 360, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease };
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            if (_isDismissing)
            {
                _isDismissing = false;
                Hide();
            }
        };
        SlideTransform.BeginAnimation(TranslateTransform.XProperty, slide);
        BeginAnimation(OpacityProperty, fade);
    }

    public void RefreshTheme(bool isDark, GlassOpacityPreset preset = GlassOpacityPreset.Clear)
    {
        _isDarkMode = isDark;
        _preset = preset;
        ApplyTheme(isDark, preset);
        RebuildNotificationsList();
    }

    private void ApplyTheme(bool isDark, GlassOpacityPreset preset)
    {
        static SolidColorBrush Freeze(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

        GlassSurface.OpacityPreset = preset;
        GlassSurface.IsDarkMode = isDark;
        GlassSurface.NotifyMoved();

        Resources["NcFgBrush"] = Freeze(isDark ? Color.FromArgb(0xF6, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xF0, 0x12, 0x13, 0x18));
        Resources["NcSubtleBrush"] = Freeze(isDark ? Color.FromArgb(0x9C, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x8C, 0x12, 0x13, 0x18));
        Resources["NcCardBgBrush"] = Freeze(isDark ? Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x48, 0xFF, 0xFF, 0xFF));
        Resources["NcCardHoverBrush"] = Freeze(isDark ? Color.FromArgb(0x36, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x6E, 0xFF, 0xFF, 0xFF));
        Resources["NcCardBorderBrush"] = Freeze(isDark ? Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x24, 0x00, 0x00, 0x00));
        Resources["NcBtnBgBrush"] = Freeze(isDark ? Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x18, 0x00, 0x00, 0x00));
    }

    private void RebuildNotificationsList()
    {
        NotificationsList.Children.Clear();
        var items = _store.GetSnapshot();
        var fg = Resources["NcFgBrush"] as Brush ?? Brushes.White;
        var subtle = Resources["NcSubtleBrush"] as Brush ?? Brushes.Gray;
        var cardBg = Resources["NcCardBgBrush"] as Brush ?? Brushes.Transparent;
        var cardHover = Resources["NcCardHoverBrush"] as Brush ?? Brushes.Transparent;
        var cardBorder = Resources["NcCardBorderBrush"] as Brush ?? Brushes.Transparent;

        CountBadge.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        CountBadgeText.Text = items.Count.ToString();
        ClearAllBtn.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (items.Count == 0)
        {
            NotificationsList.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = cardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(0.8),
                Padding = new Thickness(14, 14, 14, 14),
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = "暂无未读通知", FontSize = 13, FontWeight = FontWeights.SemiBold, FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"), Foreground = fg, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = "Antigravity、Codex、微信等新消息将自动汇总于此", FontSize = 11, FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"), Foreground = subtle, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center }
                    }
                }
            });
            return;
        }

        var now = DateTimeOffset.Now;
        foreach (var item in items)
        {
            var dock = new DockPanel { LastChildFill = true };

            var dismissBtn = new Button
            {
                Content = "✕",
                Width = 20,
                Height = 20,
                FontSize = 10,
                Foreground = subtle,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Cursor = Cursors.Hand,
                Opacity = 0.0,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6, -2, -2, 0),
                ToolTip = "移除此通知"
            };
            long itemId = item.Id;
            dismissBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _store.Dismiss(itemId);
            };
            DockPanel.SetDock(dismissBtn, System.Windows.Controls.Dock.Right);
            dock.Children.Add(dismissBtn);

            if (!string.IsNullOrWhiteSpace(item.ExePath))
            {
                var bmp = SharedIconCache.GetOrExtract(item.ExePath, 64);
                if (bmp is not null)
                {
                    var img = new Image
                    {
                        Source = bmp,
                        Width = 30,
                        Height = 30,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 2, 10, 0)
                    };
                    RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
                    DockPanel.SetDock(img, System.Windows.Controls.Dock.Left);
                    dock.Children.Add(img);
                }
            }

            var content = new StackPanel();
            var topRow = new DockPanel { LastChildFill = true };
            var timeTxt = new TextBlock
            {
                Text = NotificationHistoryStore.FormatRelativeTime(item.Timestamp, now),
                FontSize = 10.5,
                Foreground = subtle,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            DockPanel.SetDock(timeTxt, System.Windows.Controls.Dock.Right);
            topRow.Children.Add(timeTxt);
            topRow.Children.Add(new TextBlock
            {
                Text = item.AppName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = fg,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            content.Children.Add(topRow);
            content.Children.Add(new TextBlock
            {
                Text = item.Body,
                FontSize = 11.8,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = subtle,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 42,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0)
            });
            dock.Children.Add(content);

            var card = new Border
            {
                CornerRadius = new CornerRadius(14),
                Background = cardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(0.8),
                Padding = new Thickness(11, 9, 11, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = Cursors.Hand,
                Child = dock
            };
            card.MouseEnter += (_, _) =>
            {
                card.Background = cardHover;
                dismissBtn.Opacity = 0.85;
            };
            card.MouseLeave += (_, _) =>
            {
                card.Background = cardBg;
                dismissBtn.Opacity = 0.0;
            };
            string? exe = item.ExePath;
            nint hwnd = item.TargetHwnd;
            card.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _store.Dismiss(itemId);
                DismissAnimated();
                NotificationClicked?.Invoke(exe, hwnd);
            };
            NotificationsList.Children.Add(card);
        }
    }

    private void RebuildCalendarGrid()
    {
        CalendarMonthText.Text = _displayMonth.ToString("yyyy 年 M 月");
        CalendarDaysGrid.Children.Clear();

        var fg = Resources["NcFgBrush"] as Brush ?? Brushes.White;
        var subtle = Resources["NcSubtleBrush"] as Brush ?? Brushes.Gray;
        var todayAccent = new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
        todayAccent.Freeze();

        var today = DateTime.Today;
        int firstDow = (int)_displayMonth.DayOfWeek;
        var startDate = _displayMonth.AddDays(-firstDow);

        for (int i = 0; i < 42; i++)
        {
            var d = startDate.AddDays(i);
            bool inMonth = d.Month == _displayMonth.Month;
            bool isToday = d == today;

            var cell = new Border
            {
                Width = 26,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Background = isToday ? todayAccent : Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 1, 0, 1),
                Child = new TextBlock
                {
                    Text = d.Day.ToString(),
                    FontSize = 11.5,
                    FontWeight = isToday ? FontWeights.Bold : FontWeights.Normal,
                    Foreground = isToday ? Brushes.White : (inMonth ? fg : subtle),
                    Opacity = isToday ? 1.0 : (inMonth ? 0.95 : 0.45),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            CalendarDaysGrid.Children.Add(cell);
        }
    }

    private void OnClearAllClick(object sender, RoutedEventArgs e) => _store.ClearAll();
    private void OnPrevMonthClick(object sender, RoutedEventArgs e) { _displayMonth = _displayMonth.AddMonths(-1); RebuildCalendarGrid(); }
    private void OnNextMonthClick(object sender, RoutedEventArgs e) { _displayMonth = _displayMonth.AddMonths(1); RebuildCalendarGrid(); }
    private void OnTodayClick(object sender, RoutedEventArgs e) { _displayMonth = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1); RebuildCalendarGrid(); }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DismissAnimated();
        }
    }
}
