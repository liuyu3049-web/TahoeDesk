using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.MenuEngine;
using TahoeDesk.Core.SystemControl;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.ControlCenter;

public partial class ControlCenterPopup : Popup
{
    public enum SubPage
    {
        Main,
        Wifi,
        Bluetooth,
        Sound
    }

    private readonly AudioControlService _audio = new();
    private readonly BrightnessControlService _brightness = new();
    private readonly RadioControlService _radio = new();
    private readonly MediaSessionService _media = new();
    private readonly MenuCommandDispatcher _dispatcher = new();
    private readonly OutsideClickDismissHook _dismissHook;

    private static readonly SolidColorBrush ActiveBlueBrush = FreezeBrush(Color.FromRgb(0x0A, 0x84, 0xFF));
    private static readonly SolidColorBrush OffGrayBrush = FreezeBrush(Color.FromArgb(0x45, 0x8E, 0x8E, 0x93));

    private static readonly SolidColorBrush DarkFgBrush = FreezeBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightFgBrush = FreezeBrush(Color.FromArgb(0xF2, 0x10, 0x12, 0x18));
    private static readonly SolidColorBrush DarkSubtleBrush = FreezeBrush(Color.FromArgb(0xC2, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightSubtleBrush = FreezeBrush(Color.FromArgb(0xA4, 0x14, 0x18, 0x22));
    private static readonly SolidColorBrush DarkCardBgBrush = FreezeBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightCardBgBrush = FreezeBrush(Color.FromArgb(0x46, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush DarkCardBorderBrush = FreezeBrush(Color.FromArgb(0x32, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightCardBorderBrush = FreezeBrush(Color.FromArgb(0x2A, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush DarkBtnBgBrush = FreezeBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightBtnBgBrush = FreezeBrush(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
    private static readonly SolidColorBrush DarkHoverPillBrush = FreezeBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
    private static readonly SolidColorBrush LightHoverPillBrush = FreezeBrush(Color.FromArgb(0x18, 0x00, 0x00, 0x00));

    private static SolidColorBrush FreezeBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private ThemeMode _currentTheme = ThemeMode.System;
    private bool _stageManagerEnabled;
    private RadioState _radioState = RadioState.Unavailable;
    private AudioState _cachedAudio = AudioState.Unavailable;
    private MediaSessionInfo _cachedMedia = MediaSessionInfo.Empty;
    private bool _cachedHasBrightness = true;
    private int _cachedBrightness = 80;
    private bool _hasPrewarmed;
    private bool _suppressSliderEvents = true;
    private SubPage _activePage = SubPage.Main;
    private int _pendingBrightness = -1;
    private int _brightnessWorkerActive;
    private int _pendingVolume = -1;
    private int _volumeWorkerActive;
    private int _refreshVersion;

    public ControlCenterPopup()
    {
        _suppressSliderEvents = true;
        InitializeComponent();
        _suppressSliderEvents = false;
        _dismissHook = new OutsideClickDismissHook(
            CollectOpenHwnds,
            () => Dispatcher.BeginInvoke(() => IsOpen = false));

        Opened += (_, _) =>
        {
            GlassSurface.NotifyMoved();
            _dismissHook.Start();
            ApplyCachedSnapshotImmediately();
            _ = RefreshLiveStateAsync();
        };
        Closed += (_, _) =>
        {
            _dismissHook.Stop();
            SwitchPage(SubPage.Main);
        };
    }

    /// <summary>
    /// Lightweight background prewarm of native Audio &amp; Brightness only (~0.1 MB)
    /// without eagerly loading heavy WinRT Radio/SMTC assemblies at startup (~15 MB saved!).
    /// Radio &amp; Media refresh asynchronously off the UI thread on open so first open stays 0ms instant.
    /// </summary>
    public void PrewarmInBackground()
    {
        if (_hasPrewarmed) return;
        _hasPrewarmed = true;

        _ = Task.Run(async () =>
        {
            var audioTask = Task.Run(() => _audio.GetState());
            var brightTask = Task.Run(() => _brightness.TryGetBrightness(out int b) ? b : -1);

            try { _cachedAudio = await audioTask.ConfigureAwait(false); } catch { }
            try
            {
                int b = await brightTask.ConfigureAwait(false);
                _cachedHasBrightness = b >= 0;
                if (b >= 0) _cachedBrightness = b;
            }
            catch { }
        });
    }

    private void ApplyCachedSnapshotImmediately()
    {
        ApplyAudioUi(_cachedAudio);
        ApplyBrightnessUi(_cachedHasBrightness, _cachedBrightness);
        if (_radioState.HasWifi || _radioState.HasBluetooth)
        {
            ApplyRadioUi(_radioState);
        }
        if (_cachedMedia.HasMedia)
        {
            ApplyMediaUi(_cachedMedia);
        }
    }

    public nint OwnerAnchorHwnd { get; set; }

    public event Action<ThemeMode>? ThemeChangeRequested;
    public event Action<bool>? StageManagerToggleRequested;

    public void SwitchPage(SubPage page)
    {
        _activePage = page;
        MainBentoView.Visibility = page == SubPage.Main ? Visibility.Visible : Visibility.Collapsed;
        WifiSubPage.Visibility = page == SubPage.Wifi ? Visibility.Visible : Visibility.Collapsed;
        BluetoothSubPage.Visibility = page == SubPage.Bluetooth ? Visibility.Visible : Visibility.Collapsed;
        SoundSubPage.Visibility = page == SubPage.Sound ? Visibility.Visible : Visibility.Collapsed;

        if (IsOpen)
        {
            if (page == SubPage.Wifi) _ = RefreshWifiListAsync();
            else if (page == SubPage.Bluetooth) _ = RefreshBluetoothListAsync();
            else if (page == SubPage.Sound) _ = RefreshSoundSubPageAsync();
        }
    }

    private IEnumerable<nint> CollectOpenHwnds()
    {
        if (OwnerAnchorHwnd != 0) yield return OwnerAnchorHwnd;
        if (Child is not null && PresentationSource.FromVisual(Child) is HwndSource src && src.Handle != 0)
        {
            yield return src.Handle;
        }
    }

    public void ConfigureVisuals(DxgiBackdropSampler? sampler, GlassSettings settings, bool isDarkMode)
    {
        _currentTheme = settings.Theme;
        _stageManagerEnabled = settings.EnableStageManager;
        ApplyStageManagerUi(_stageManagerEnabled);
        if (sampler is not null)
        {
            GlassSurface.AttachSampler(sampler);
        }
        GlassSurface.OpacityPreset = settings.OpacityPreset;
        GlassSurface.IsDarkMode = isDarkMode;
        GlassSurface.NotifyMoved();

        Resources["CcFgBrush"] = isDarkMode ? DarkFgBrush : LightFgBrush;
        Resources["CcSubtleBrush"] = isDarkMode ? DarkSubtleBrush : LightSubtleBrush;
        Resources["CcCardBgBrush"] = isDarkMode ? DarkCardBgBrush : LightCardBgBrush;
        Resources["CcCardBorderBrush"] = isDarkMode ? DarkCardBorderBrush : LightCardBorderBrush;
        Resources["CcBtnBgBrush"] = isDarkMode ? DarkBtnBgBrush : LightBtnBgBrush;
        Resources["CcHoverPillBrush"] = isDarkMode ? DarkHoverPillBrush : LightHoverPillBrush;

        ThemeModeText.Text = settings.Theme switch
        {
            ThemeMode.Dark => "深色",
            ThemeMode.Light => "浅色",
            _ => "跟随系统"
        };
    }

    public async Task RefreshLiveStateAsync()
    {
        int version = Interlocked.Increment(ref _refreshVersion);

        // Fire all 4 hardware/WinRT queries concurrently off the UI thread so NOTHING stalls opening!
        var audioTask = Task.Run(() => _audio.GetState());
        var brightTask = Task.Run(() => _brightness.TryGetBrightness(out int b) ? b : -1);
        var radioTask = Task.Run(() => _radio.GetStateAsync());
        var mediaTask = Task.Run(() => _media.GetCurrentMediaAsync());

        _ = audioTask.ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            _cachedAudio = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsOpen && version == Volatile.Read(ref _refreshVersion)) ApplyAudioUi(_cachedAudio);
            });
        }, TaskScheduler.Default);

        _ = brightTask.ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            int val = t.Result;
            _cachedHasBrightness = val >= 0;
            if (val >= 0) _cachedBrightness = val;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsOpen && version == Volatile.Read(ref _refreshVersion)) ApplyBrightnessUi(_cachedHasBrightness, _cachedBrightness);
            });
        }, TaskScheduler.Default);

        _ = radioTask.ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            _radioState = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsOpen && version == Volatile.Read(ref _refreshVersion)) ApplyRadioUi(_radioState);
            });
        }, TaskScheduler.Default);

        _ = mediaTask.ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            _cachedMedia = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (IsOpen && version == Volatile.Read(ref _refreshVersion)) ApplyMediaUi(_cachedMedia);
            });
        }, TaskScheduler.Default);

        await Task.WhenAll(audioTask, brightTask, radioTask, mediaTask);

        if (!IsOpen || version != Volatile.Read(ref _refreshVersion)) return;
        if (_activePage == SubPage.Wifi) await RefreshWifiListAsync();
        else if (_activePage == SubPage.Bluetooth) await RefreshBluetoothListAsync();
        else if (_activePage == SubPage.Sound) await RefreshSoundSubPageAsync();
    }

    private void ApplyAudioUi(AudioState audio)
    {
        _suppressSliderEvents = true;
        try
        {
            VolumeSlider.Value = audio.VolumePercent;
            VolumeValueText.Text = audio.IsMuted ? "静音" : $"{audio.VolumePercent}%";
            MuteGlyph.Text = audio.IsMuted || audio.VolumePercent == 0 ? "🔇" : (audio.VolumePercent < 45 ? "🔉" : "🔊");
        }
        finally
        {
            _suppressSliderEvents = false;
        }
    }

    private void ApplyBrightnessUi(bool hasBrightness, int brightPct)
    {
        _suppressSliderEvents = true;
        try
        {
            BrightnessCard.Visibility = hasBrightness ? Visibility.Visible : Visibility.Collapsed;
            if (hasBrightness)
            {
                BrightnessSlider.Value = brightPct;
                BrightnessValueText.Text = $"{brightPct}%";
            }
        }
        finally
        {
            _suppressSliderEvents = false;
        }
    }

    private void ApplyRadioUi(RadioState state)
    {
        WifiToggleBtn.IsEnabled = state.HasWifi;
        WifiCircle.Background = state.HasWifi && state.WifiOn ? ActiveBlueBrush : OffGrayBrush;
        WifiStatusText.Text = !state.HasWifi
            ? "不可用"
            : (state.WifiOn ? (string.IsNullOrWhiteSpace(state.WifiSsid) ? "已开启" : state.WifiSsid) : "已关闭");
        WifiSubToggleText.Text = state.WifiOn ? "已开启" : "已关闭";

        BtToggleBtn.IsEnabled = state.HasBluetooth;
        BtCircle.Background = state.HasBluetooth && state.BluetoothOn ? ActiveBlueBrush : OffGrayBrush;
        BtStatusText.Text = !state.HasBluetooth ? "不可用" : (state.BluetoothOn ? "已开启" : "已关闭");
        BtSubToggleText.Text = state.BluetoothOn ? "已开启" : "已关闭";
    }

    private async Task RefreshWifiListAsync()
    {
        var networks = await Task.Run(() => _radio.GetAvailableWifiNetworks());
        WifiNetworksList.Children.Clear();

        var fgBrush = Resources["CcFgBrush"] as Brush ?? Brushes.White;
        var subBrush = Resources["CcSubtleBrush"] as Brush ?? Brushes.Gray;
        var hoverBrush = Resources["CcHoverPillBrush"] as Brush ?? Brushes.Transparent;

        if (networks.Count == 0)
        {
            WifiNetworksList.Children.Add(new TextBlock
            {
                Text = _radioState.WifiOn ? "未扫描到附近 Wi-Fi" : "Wi-Fi 已关闭，请点击右上角开启",
                FontSize = 12,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = subBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 22, 8, 22)
            });
            return;
        }

        foreach (var net in networks)
        {
            var dock = new DockPanel { LastChildFill = true };
            var status = new TextBlock
            {
                Text = net.IsConnected ? "✓ 已连接" : (net.HasSavedProfile ? $"{net.SignalQuality}%" : "需密码"),
                FontSize = 11,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = net.IsConnected ? new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)) : subBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(status, System.Windows.Controls.Dock.Right);
            dock.Children.Add(status);

            var badge = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Background = net.IsConnected
                    ? new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0x38, 0x8E, 0x8E, 0x93)),
                Margin = new Thickness(0, 0, 9, 0),
                Child = new TextBlock
                {
                    Text = net.IsSecured ? "🔒" : "Wi",
                    FontSize = 10,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            DockPanel.SetDock(badge, System.Windows.Controls.Dock.Left);
            dock.Children.Add(badge);

            dock.Children.Add(new TextBlock
            {
                Text = net.Ssid,
                FontSize = 12.5,
                FontWeight = net.IsConnected ? FontWeights.SemiBold : FontWeights.Normal,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = fgBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var row = new Border
            {
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 1, 0, 1),
                CornerRadius = new CornerRadius(9),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = dock
            };
            row.MouseEnter += (_, _) => row.Background = hoverBrush;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += async (_, e) =>
            {
                e.Handled = true;
                if (net.IsConnected) return;

                if (net.HasSavedProfile && !string.IsNullOrWhiteSpace(net.ProfileName))
                {
                    status.Text = "连接中…";
                    await Task.Run(() => _radio.ConnectToSavedWifiProfile(net.ProfileName));
                    await Task.Delay(900);
                    await RefreshLiveStateAsync();
                }
                else
                {
                    IsOpen = false;
                    LaunchUri("ms-availablenetworks:");
                }
            };

            WifiNetworksList.Children.Add(row);
        }
    }

    private async Task RefreshBluetoothListAsync()
    {
        var devices = await Task.Run(() => _radio.GetPairedBluetoothDevices());
        BluetoothDevicesList.Children.Clear();

        var fgBrush = Resources["CcFgBrush"] as Brush ?? Brushes.White;
        var subBrush = Resources["CcSubtleBrush"] as Brush ?? Brushes.Gray;
        var hoverBrush = Resources["CcHoverPillBrush"] as Brush ?? Brushes.Transparent;

        if (devices.Count == 0)
        {
            BluetoothDevicesList.Children.Add(new TextBlock
            {
                Text = _radioState.BluetoothOn ? "暂无已配对蓝牙设备" : "蓝牙已关闭，请点击右上角开启",
                FontSize = 12,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = subBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 22, 8, 22)
            });
            return;
        }

        foreach (var dev in devices)
        {
            var dock = new DockPanel { LastChildFill = true };
            var status = new TextBlock
            {
                Text = dev.IsConnected ? "已连接" : "已配对",
                FontSize = 11,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = dev.IsConnected ? new SolidColorBrush(Color.FromRgb(0x34, 0xC7, 0x59)) : subBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            DockPanel.SetDock(status, System.Windows.Controls.Dock.Right);
            dock.Children.Add(status);

            var badge = new Border
            {
                Width = 24,
                Height = 24,
                CornerRadius = new CornerRadius(12),
                Background = dev.IsConnected
                    ? new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF))
                    : new SolidColorBrush(Color.FromArgb(0x38, 0x8E, 0x8E, 0x93)),
                Margin = new Thickness(0, 0, 9, 0),
                Child = new TextBlock
                {
                    Text = "BT",
                    FontSize = 9.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            DockPanel.SetDock(badge, System.Windows.Controls.Dock.Left);
            dock.Children.Add(badge);

            dock.Children.Add(new TextBlock
            {
                Text = dev.Name,
                FontSize = 12.5,
                FontWeight = dev.IsConnected ? FontWeights.SemiBold : FontWeights.Normal,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = fgBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var row = new Border
            {
                Padding = new Thickness(8, 7, 8, 7),
                Margin = new Thickness(0, 1, 0, 1),
                CornerRadius = new CornerRadius(9),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = dock
            };
            row.MouseEnter += (_, _) => row.Background = hoverBrush;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                IsOpen = false;
                LaunchUri("ms-settings:bluetooth");
            };

            BluetoothDevicesList.Children.Add(row);
        }
    }

    private void ApplyMediaUi(MediaSessionInfo media)
    {
        if (!media.HasMedia)
        {
            MediaTitleText.Text = "未在播放";
            MediaArtistText.Text = "打开音乐或视频即可在此控制";
            PlayPauseGlyph.Text = "▶";
            MediaArtworkImage.Source = null;
            MediaFallbackGlyph.Visibility = Visibility.Visible;
            return;
        }

        MediaTitleText.Text = media.Title;
        MediaArtistText.Text = media.FormattedSubtitle;
        PlayPauseGlyph.Text = media.IsPlaying ? "⏸" : "▶";

        if (media.ThumbnailBytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(media.ThumbnailBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();
                MediaArtworkImage.Source = bmp;
                MediaFallbackGlyph.Visibility = Visibility.Collapsed;
                return;
            }
            catch { }
        }

        MediaArtworkImage.Source = null;
        MediaFallbackGlyph.Visibility = Visibility.Visible;
    }

    private void OnBackToMainClick(object sender, RoutedEventArgs e) => SwitchPage(SubPage.Main);
    private void OnOpenWifiSubPage(object sender, RoutedEventArgs e) => SwitchPage(SubPage.Wifi);
    private void OnOpenBluetoothSubPage(object sender, RoutedEventArgs e) => SwitchPage(SubPage.Bluetooth);
    private void OnOpenSoundSubPage(object sender, RoutedEventArgs e) => SwitchPage(SubPage.Sound);

    private void OnOpenSoundSettings(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        LaunchUri("ms-settings:sound");
    }

    private async Task RefreshSoundSubPageAsync()
    {
        var devTask = Task.Run(() => _audio.GetOutputDevices());
        var sessTask = Task.Run(() => _audio.GetAppSessions());
        await Task.WhenAll(devTask, sessTask);
        if (!IsOpen || _activePage != SubPage.Sound) return;

        var fgBrush = Resources["CcFgBrush"] as Brush ?? Brushes.White;
        var subBrush = Resources["CcSubtleBrush"] as Brush ?? Brushes.Gray;
        var hoverBrush = Resources["CcHoverPillBrush"] as Brush ?? Brushes.Transparent;

        AudioDevicesList.Children.Clear();
        var devices = devTask.Result;
        if (devices.Count == 0)
        {
            AudioDevicesList.Children.Add(new TextBlock
            {
                Text = "未检测到可用音频输出设备",
                FontSize = 12,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = subBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 14, 8, 14)
            });
        }
        else
        {
            foreach (var dev in devices)
            {
                var dock = new DockPanel { LastChildFill = true };
                var check = new TextBlock
                {
                    Text = dev.IsDefault ? "✓" : string.Empty,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    Foreground = ActiveBlueBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 2, 0)
                };
                DockPanel.SetDock(check, System.Windows.Controls.Dock.Right);
                dock.Children.Add(check);

                var badge = new Border
                {
                    Width = 22,
                    Height = 22,
                    CornerRadius = new CornerRadius(11),
                    Background = dev.IsDefault ? ActiveBlueBrush : OffGrayBrush,
                    Margin = new Thickness(0, 0, 8, 0),
                    Child = new TextBlock
                    {
                        Text = "🔊",
                        FontSize = 10,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
                DockPanel.SetDock(badge, System.Windows.Controls.Dock.Left);
                dock.Children.Add(badge);

                dock.Children.Add(new TextBlock
                {
                    Text = dev.FriendlyName,
                    FontSize = 12,
                    FontWeight = dev.IsDefault ? FontWeights.SemiBold : FontWeights.Normal,
                    FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                    Foreground = fgBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });

                string devId = dev.Id;
                bool isDefault = dev.IsDefault;
                var rowBtn = new Button
                {
                    Style = TryFindResource("CcRoundedButtonStyle") as Style,
                    Focusable = false,
                    Padding = new Thickness(7, 6, 7, 6),
                    Margin = new Thickness(0, 1, 0, 1),
                    Content = dock
                };
                rowBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    if (isDefault) return;
                    rowBtn.IsEnabled = false;
                    check.Text = "…";
                    await Task.Run(() => _audio.SetDefaultOutputDevice(devId));
                    await Task.Delay(120);
                    var freshAudio = await Task.Run(() => _audio.GetState());
                    _cachedAudio = freshAudio;
                    ApplyAudioUi(freshAudio);
                    await RefreshSoundSubPageAsync();
                };
                AudioDevicesList.Children.Add(rowBtn);
            }
        }

        AudioSessionsList.Children.Clear();
        var sessions = sessTask.Result;
        if (sessions.Count == 0)
        {
            AudioSessionsList.Children.Add(new TextBlock
            {
                Text = "当前暂无独立发声应用",
                FontSize = 12,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = subBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(8, 16, 8, 16)
            });
            return;
        }

        foreach (var sess in sessions)
        {
            var stack = new StackPanel { Margin = new Thickness(4, 4, 4, 6) };
            var top = new DockPanel { Margin = new Thickness(0, 0, 0, 3), LastChildFill = true };

            var pctLabel = new TextBlock
            {
                Text = sess.IsMuted ? "静音" : $"{sess.VolumePercent}%",
                FontSize = 10.5,
                Foreground = subBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            DockPanel.SetDock(pctLabel, System.Windows.Controls.Dock.Right);
            top.Children.Add(pctLabel);

            var muteBtn = new Button
            {
                Style = TryFindResource("CcRoundedButtonStyle") as Style,
                Width = 22,
                Height = 20,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0),
                Content = new TextBlock
                {
                    Text = sess.IsMuted || sess.VolumePercent == 0 ? "🔇" : "🔊",
                    FontSize = 11,
                    Foreground = fgBrush
                }
            };
            DockPanel.SetDock(muteBtn, System.Windows.Controls.Dock.Left);
            top.Children.Add(muteBtn);

            if (!string.IsNullOrWhiteSpace(sess.ExecutablePath))
            {
                var appIcon = SharedIconCache.GetOrExtract(sess.ExecutablePath, 48);
                if (appIcon is not null)
                {
                    var ico = new Image
                    {
                        Source = appIcon,
                        Width = 14,
                        Height = 14,
                        Stretch = Stretch.Uniform,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    DockPanel.SetDock(ico, System.Windows.Controls.Dock.Left);
                    top.Children.Add(ico);
                }
            }

            top.Children.Add(new TextBlock
            {
                Text = sess.DisplayName,
                FontSize = 11.5,
                FontWeight = FontWeights.Medium,
                FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
                Foreground = fgBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var slider = new Slider
            {
                Minimum = 0,
                Maximum = 100,
                Value = sess.VolumePercent,
                IsMoveToPointEnabled = true
            };

            uint targetPid = sess.ProcessId;
            bool isSys = sess.IsSystemSounds;
            bool localMuted = sess.IsMuted;

            muteBtn.Click += (_, _) =>
            {
                localMuted = !localMuted;
                pctLabel.Text = localMuted ? "静音" : $"{(int)Math.Round(slider.Value)}%";
                if (muteBtn.Content is TextBlock tb) tb.Text = localMuted ? "🔇" : "🔊";
                _ = Task.Run(() => _audio.ToggleAppSessionMute(targetPid, isSys));
            };

            slider.ValueChanged += (_, ev) =>
            {
                int val = (int)Math.Round(ev.NewValue);
                localMuted = false;
                pctLabel.Text = $"{val}%";
                if (muteBtn.Content is TextBlock tb) tb.Text = val == 0 ? "🔇" : "🔊";
                _ = Task.Run(() => _audio.SetAppSessionVolume(targetPid, isSys, val));
            };

            stack.Children.Add(top);
            stack.Children.Add(slider);
            AudioSessionsList.Children.Add(stack);
        }
    }

    private async void OnWifiToggleClick(object sender, RoutedEventArgs e)
    {
        if (!_radioState.HasWifi) return;
        await _radio.SetWifiEnabledAsync(!_radioState.WifiOn);
        await Task.Delay(260);
        await RefreshLiveStateAsync();
    }

    private async void OnBluetoothToggleClick(object sender, RoutedEventArgs e)
    {
        if (!_radioState.HasBluetooth) return;
        await _radio.SetBluetoothEnabledAsync(!_radioState.BluetoothOn);
        await Task.Delay(260);
        await RefreshLiveStateAsync();
    }

    private void OnOpenAvailableNetworksFlyout(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        LaunchUri("ms-availablenetworks:");
    }

    private void OnOpenBluetoothSettings(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        LaunchUri("ms-settings:bluetooth");
    }

    private void OnClipboardClick(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        _dispatcher.Dispatch(0, new MenuInvokeAction(MenuActionKind.KeyboardShortcut, Shortcut: "Win+V"));
    }

    private void OnFocusClick(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        LaunchUri("ms-settings:quiethours");
    }

    private void OnThemeCycleClick(object sender, RoutedEventArgs e)
    {
        var next = _currentTheme switch
        {
            ThemeMode.System => ThemeMode.Dark,
            ThemeMode.Dark => ThemeMode.Light,
            _ => ThemeMode.System
        };
        _currentTheme = next;
        ThemeChangeRequested?.Invoke(next);
    }

    private void ApplyStageManagerUi(bool enabled)
    {
        StageManagerCircle.Background = enabled ? ActiveBlueBrush : OffGrayBrush;
        StageManagerStatusText.Text = enabled ? "已开启" : "已关闭";
    }

    private void OnStageManagerToggleClick(object sender, RoutedEventArgs e)
    {
        _stageManagerEnabled = !_stageManagerEnabled;
        ApplyStageManagerUi(_stageManagerEnabled);
        StageManagerToggleRequested?.Invoke(_stageManagerEnabled);
    }

    private void OnMissionControlClick(object sender, RoutedEventArgs e)
    {
        IsOpen = false;
        _dispatcher.Dispatch(0, new MenuInvokeAction(MenuActionKind.KeyboardShortcut, Shortcut: "Win+Tab"));
    }

    private void OnBrightnessChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents) return;
        int pct = (int)Math.Round(e.NewValue);
        BrightnessValueText.Text = $"{pct}%";

        // Coalesce slow DDC/CI hardware I2C commands on a single background worker -> 120fps buttery slider!
        Interlocked.Exchange(ref _pendingBrightness, pct);
        if (Interlocked.CompareExchange(ref _brightnessWorkerActive, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        int target = Interlocked.Exchange(ref _pendingBrightness, -1);
                        if (target < 0) break;
                        _brightness.TrySetBrightness(target);
                        await Task.Delay(35);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _brightnessWorkerActive, 0);
                    if (Volatile.Read(ref _pendingBrightness) >= 0 && Interlocked.CompareExchange(ref _brightnessWorkerActive, 1, 0) == 0)
                    {
                        int finalVal = Interlocked.Exchange(ref _pendingBrightness, -1);
                        if (finalVal >= 0) _brightness.TrySetBrightness(finalVal);
                        Interlocked.Exchange(ref _brightnessWorkerActive, 0);
                    }
                }
            });
        }
    }

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppressSliderEvents) return;
        int pct = (int)Math.Round(e.NewValue);
        VolumeValueText.Text = $"{pct}%";
        MuteGlyph.Text = pct == 0 ? "🔇" : (pct < 45 ? "🔉" : "🔊");
        _cachedAudio = _cachedAudio with { VolumePercent = pct, IsMuted = false };

        Interlocked.Exchange(ref _pendingVolume, pct);
        if (Interlocked.CompareExchange(ref _volumeWorkerActive, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try
                {
                    while (true)
                    {
                        int target = Interlocked.Exchange(ref _pendingVolume, -1);
                        if (target < 0) break;
                        _audio.SetVolumePercent(target, fromControlCenter: true);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _volumeWorkerActive, 0);
                    if (Volatile.Read(ref _pendingVolume) >= 0 && Interlocked.CompareExchange(ref _volumeWorkerActive, 1, 0) == 0)
                    {
                        int finalVal = Interlocked.Exchange(ref _pendingVolume, -1);
                        if (finalVal >= 0) _audio.SetVolumePercent(finalVal, fromControlCenter: true);
                        Interlocked.Exchange(ref _volumeWorkerActive, 0);
                    }
                }
            });
        }
    }

    private void OnMuteToggleClick(object sender, RoutedEventArgs e)
    {
        _audio.ToggleMute(fromControlCenter: true);
        var state = _audio.GetState();
        VolumeValueText.Text = state.IsMuted ? "静音" : $"{state.VolumePercent}%";
        MuteGlyph.Text = state.IsMuted || state.VolumePercent == 0 ? "🔇" : (state.VolumePercent < 45 ? "🔉" : "🔊");
    }

    private async void OnPrevTrackClick(object sender, RoutedEventArgs e)
    {
        await _media.PreviousTrackAsync();
        await Task.Delay(250);
        ApplyMediaUi(await _media.GetCurrentMediaAsync());
    }

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        await _media.TogglePlayPauseAsync();
        await Task.Delay(200);
        ApplyMediaUi(await _media.GetCurrentMediaAsync());
    }

    private async void OnNextTrackClick(object sender, RoutedEventArgs e)
    {
        await _media.NextTrackAsync();
        await Task.Delay(250);
        ApplyMediaUi(await _media.GetCurrentMediaAsync());
    }

    private static void LaunchUri(string uri)
    {
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { }
    }
}
