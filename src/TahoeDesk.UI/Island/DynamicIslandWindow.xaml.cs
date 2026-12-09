using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.SystemControl;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.Island;

/// <summary>
/// Unified macOS Tahoe 26 Dynamic Island + Now Playing Lyrics/Spectrum Pill.
/// Hidden at 0% idle CPU when no media is playing and no live status pulse is active.
/// </summary>
public partial class DynamicIslandWindow : Window
{
    // Lazily created ONLY once system audio actually plays so Microsoft.Windows.SDK.NET.dll (~25 MB)
    // is never loaded into RAM at idle startup!
    private MediaSessionService? _mediaService;
    private readonly AudioPeakMeterService _peakMeter = new();
    private readonly DispatcherTimer _mediaPollTimer;
    private readonly DispatcherTimer _spectrumTimer;
    private readonly DispatcherTimer _collapseDelayTimer;
    private readonly DispatcherTimer _statusPulseTimer;

    private MonitorContext _monitor;
    private MediaSessionInfo _currentMedia = MediaSessionInfo.Empty;
    private nint _selfHwnd;
    private byte[]? _lastArtBytes;
    private bool _isExpanded;
    private bool _statusPulseActive;
    private bool _enabled = true;
    private bool _smtcActivated;
    private double _animPhase;
    private volatile float _latestAudioPeak;
    private int _peakReadInFlight;

    public DynamicIslandWindow(MonitorContext monitor, DxgiBackdropSampler sampler, GlassSettings settings)
    {
        _ = sampler;
        InitializeComponent();
        _monitor = monitor;

        SourceInitialized += (_, _) =>
        {
            _selfHwnd = new WindowInteropHelper(this).Handle;
            WindowInteropHelperEx.ApplyShellOverlayStyles(_selfHwnd);
            EnsureAboveMenuBar();
        };

        _mediaPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _mediaPollTimer.Tick += (_, _) => _ = PollMediaAsync();

        _spectrumTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(75) };
        _spectrumTimer.Tick += (_, _) => StepSpectrumBars();

        _collapseDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(380) };
        _collapseDelayTimer.Tick += (_, _) =>
        {
            _collapseDelayTimer.Stop();
            if (!IsMouseOver) SetExpanded(false);
        };

        _statusPulseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.4) };
        _statusPulseTimer.Tick += (_, _) =>
        {
            _statusPulseTimer.Stop();
            _statusPulseActive = false;
            ReconcileVisibilityAndContent();
        };

        SizeChanged += (_, _) => PositionTopCenter();
        ApplySettings(settings);
    }

    public event Action<string[]>? FilesDroppedOnIsland;

    public void ApplySettings(GlassSettings settings)
    {
        _enabled = settings.EnableDynamicIsland;

        if (!_enabled)
        {
            _mediaPollTimer.Stop();
            _spectrumTimer.Stop();
            if (IsVisible) Hide();
        }
        else if (!_mediaPollTimer.IsEnabled)
        {
            _mediaPollTimer.Start();
            _ = PollMediaAsync();
        }
    }

    public void EnsureAboveMenuBar()
    {
        if (!IsVisible || _selfHwnd == 0) return;
        nint fg = TahoeDesk.Core.Discovery.WindowTracker.GetCurrentForegroundHwnd();
        if (fg != 0 && TahoeDesk.Core.Discovery.WindowTracker.IsWindowTopmost(fg)) return;
        WindowInteropHelperEx.EnsureTopmost(_selfHwnd);
    }

    public void UpdateMonitor(MonitorContext monitor)
    {
        _monitor = monitor;
        PositionTopCenter();
    }

    public void ShowStatusPulse(string glyph, string title, string? subtitle = null)
    {
        if (!_enabled) return;

        _statusPulseActive = true;
        _statusPulseTimer.Stop();
        _statusPulseTimer.Start();

        MiniAlbumArt.Source = null;
        MiniStatusGlyph.Text = glyph;
        MiniStatusGlyph.Visibility = Visibility.Visible;
        SpectrumPanel.Visibility = Visibility.Collapsed;
        CompactText.Text = string.IsNullOrWhiteSpace(subtitle) ? title : $"{title} · {subtitle}";

        if (!IsVisible)
        {
            SetExpanded(false);
            PositionTopCenter();
            Show();
        }
        else
        {
            PositionTopCenter();
        }
        EnsureAboveMenuBar();
    }

    public void StopAndDispose()
    {
        _mediaPollTimer.Stop();
        _spectrumTimer.Stop();
        _collapseDelayTimer.Stop();
        _statusPulseTimer.Stop();
        _peakMeter.ResetDevice();
        _lastArtBytes = null;
        MiniAlbumArt.Source = null;
        ExpandedAlbumArt.Source = null;
        if (IsVisible) Hide();
    }

    private async Task PollMediaAsync()
    {
        if (!_enabled) return;

        // Zero-WinRT idle gate: while no audio has played yet, probe lightweight CoreAudio peak meter (~0 KB)
        // instead of loading the 25 MB WinRT SDK projection at startup!
        if (!_smtcActivated)
        {
            if (_peakMeter.GetPeakLevel() <= 0.001f)
            {
                return;
            }
            _smtcActivated = true;
        }

        _mediaService ??= new MediaSessionService();
        string? prevTitle = _currentMedia.HasMedia ? _currentMedia.Title : null;
        string? prevArtist = _currentMedia.HasMedia ? _currentMedia.Artist : null;
        var info = await _mediaService.GetCurrentMediaAsync(prevTitle, prevArtist, _lastArtBytes).ConfigureAwait(false);
        await Dispatcher.InvokeAsync(() =>
        {
            _currentMedia = info;
            var targetInterval = info.IsPlaying ? TimeSpan.FromSeconds(2.0) : TimeSpan.FromSeconds(3.5);
            if (_mediaPollTimer.Interval != targetInterval)
            {
                _mediaPollTimer.Interval = targetInterval;
            }
            if (!_statusPulseActive)
            {
                ReconcileVisibilityAndContent();
            }
        });
    }

    private void ReconcileVisibilityAndContent()
    {
        if (!_enabled)
        {
            _spectrumTimer.Stop();
            if (IsVisible) Hide();
            return;
        }

        if (_statusPulseActive) return;

        bool hasActiveMedia = _currentMedia.HasMedia && _currentMedia.IsPlaying;
        if (!hasActiveMedia && !_isExpanded)
        {
            _spectrumTimer.Stop();
            _peakMeter.ResetDevice();
            if (!_currentMedia.HasMedia && _lastArtBytes is not null)
            {
                _lastArtBytes = null;
                MiniAlbumArt.Source = null;
                ExpandedAlbumArt.Source = null;
            }
            if (IsVisible) Hide();
            return;
        }

        if (_currentMedia.HasMedia)
        {
            string line = string.IsNullOrWhiteSpace(_currentMedia.Artist)
                ? _currentMedia.Title
                : $"{_currentMedia.Title} · {_currentMedia.Artist}";
            CompactText.Text = line;
            ExpandedTitle.Text = _currentMedia.Title;
            ExpandedSubtitle.Text = string.IsNullOrWhiteSpace(_currentMedia.Artist) ? "正在播放" : _currentMedia.Artist;
            PlayPauseBtn.Content = _currentMedia.IsPlaying ? "⏸" : "▶";
            MediaControlsPanel.Visibility = Visibility.Visible;

            UpdateAlbumArt(_currentMedia.ThumbnailBytes);
            SpectrumPanel.Visibility = _currentMedia.IsPlaying ? Visibility.Visible : Visibility.Collapsed;

            if (_currentMedia.IsPlaying)
            {
                if (!_spectrumTimer.IsEnabled) _spectrumTimer.Start();
            }
            else
            {
                _spectrumTimer.Stop();
            }

            if (!IsVisible)
            {
                PositionTopCenter();
                Show();
            }
            else
            {
                PositionTopCenter();
            }
            EnsureAboveMenuBar();
        }
    }

    private void UpdateAlbumArt(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0)
        {
            _lastArtBytes = null;
            MiniAlbumArt.Source = null;
            ExpandedAlbumArt.Source = null;
            MiniStatusGlyph.Text = "♪";
            MiniStatusGlyph.Visibility = Visibility.Visible;
            ExpandedArtFallback.Visibility = Visibility.Visible;
            return;
        }

        if (_lastArtBytes is not null && _lastArtBytes.Length == bytes.Length && _lastArtBytes.AsSpan().SequenceEqual(bytes))
        {
            return;
        }

        _lastArtBytes = bytes;
        try
        {
            using var ms = new MemoryStream(bytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 128;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();

            MiniAlbumArt.Source = bmp;
            ExpandedAlbumArt.Source = bmp;
            MiniStatusGlyph.Visibility = Visibility.Collapsed;
            ExpandedArtFallback.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private void StepSpectrumBars()
    {
        if (!IsVisible || _isExpanded || !_currentMedia.IsPlaying) return;
        _animPhase += 0.42;

        // Sample CoreAudio COM peak meter off the WPF UI thread (never stall UI thread on Audiosrv RPC!)
        if (System.Threading.Interlocked.CompareExchange(ref _peakReadInFlight, 1, 0) == 0)
        {
            _ = Task.Run(() =>
            {
                try { _latestAudioPeak = _peakMeter.GetPeakLevel(); }
                catch { }
                finally { System.Threading.Interlocked.Exchange(ref _peakReadInFlight, 0); }
            });
        }

        double amp = Math.Clamp(0.28 + _latestAudioPeak * 1.15, 0.22, 1.0);

        // Pure GPU ScaleTransform.ScaleY -> ZERO WPF Measure/Arrange layout passes at 13.3 Hz!
        Bar0Scale.ScaleY = (3.0 + 9.0 * amp * (0.55 + 0.45 * Math.Sin(_animPhase * 1.1))) / 12.0;
        Bar1Scale.ScaleY = (3.0 + 9.0 * amp * (0.55 + 0.45 * Math.Sin(_animPhase * 1.5 + 1.1))) / 12.0;
        Bar2Scale.ScaleY = (3.0 + 9.0 * amp * (0.55 + 0.45 * Math.Sin(_animPhase * 1.3 + 2.4))) / 12.0;
        Bar3Scale.ScaleY = (3.0 + 9.0 * amp * (0.55 + 0.45 * Math.Sin(_animPhase * 1.7 + 0.6))) / 12.0;
    }

    private void SetExpanded(bool expanded)
    {
        if (_isExpanded == expanded) return;
        _isExpanded = expanded;
        CompactPill.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        ExpandedCard.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.InvokeAsync(PositionTopCenter, DispatcherPriority.Loaded);
    }

    private void PositionTopCenter()
    {
        double scale = Math.Max(0.5, _monitor.DpiScale);
        double monL = _monitor.Bounds.Left / scale;
        double monT = _monitor.Bounds.Top / scale;
        double w = ActualWidth > 10 ? ActualWidth : (_isExpanded ? 356 : 190);
        Left = monL + (_monitor.WidthDip - w) * 0.5;
        Top = _isExpanded ? monT + 2 : monT + 2;
    }

    private void OnIslandMouseEnter(object sender, MouseEventArgs e)
    {
        _collapseDelayTimer.Stop();
        if (_currentMedia.HasMedia)
        {
            SetExpanded(true);
        }
    }

    private void OnIslandMouseLeave(object sender, MouseEventArgs e)
    {
        _collapseDelayTimer.Stop();
        _collapseDelayTimer.Start();
    }

    private void OnCompactPillClick(object sender, MouseButtonEventArgs e)
    {
        if (_currentMedia.HasMedia)
        {
            SetExpanded(!_isExpanded);
        }
    }

    private async void OnPrevClick(object sender, RoutedEventArgs e)
    {
        if (_mediaService is null) return;
        await _mediaService.PreviousTrackAsync();
        await Task.Delay(250);
        await PollMediaAsync();
    }

    private async void OnPlayPauseClick(object sender, RoutedEventArgs e)
    {
        if (_mediaService is null) return;
        await _mediaService.TogglePlayPauseAsync();
        await Task.Delay(250);
        await PollMediaAsync();
    }

    private async void OnNextClick(object sender, RoutedEventArgs e)
    {
        if (_mediaService is null) return;
        await _mediaService.NextTrackAsync();
        await Task.Delay(250);
        await PollMediaAsync();
    }

    private void OnIslandDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            SetExpanded(true);
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnIslandDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            FilesDroppedOnIsland?.Invoke(files);
        }
    }
}
