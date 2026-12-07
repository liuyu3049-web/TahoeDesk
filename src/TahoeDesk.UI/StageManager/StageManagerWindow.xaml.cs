using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Dock;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Authentic macOS Stage Manager left-edge workspace strip coordinator.
/// Sizes every floating 3D-tilted card strictly proportionally to its real window dimensions
/// (tall narrow windows look tall & narrow, wide windows look wide & large — never uniform boxes),
/// captures live snapshots before minimization and on gentle background cadence, and preserves
/// transparent desktop gaps between cards.
/// </summary>
public sealed class StageManagerWindow
{
    private const int SW_MINIMIZE = 6;
    private const int MaxCards = 5;

    private readonly List<StageCardWindow> _cardPool = new(MaxCards);
    private readonly WindowSnapshotCache<BitmapSource> _snapshotCache;
    private readonly DispatcherTimer _liveRefreshTimer;
    private MonitorContext _monitor;
    private bool _isDarkMode;
    private GlassOpacityPreset _preset;
    private nint _lastForegroundHwnd;
    private IReadOnlyList<WindowInfo> _lastWindows = [];
    private IReadOnlyList<string>? _lastMru;
    private string _lastSignature = string.Empty;
    private bool _closed;

    public StageManagerWindow(
        MonitorContext monitor,
        DxgiBackdropSampler? sampler,
        GlassOpacityPreset preset,
        bool isDarkMode,
        WindowSnapshotCache<BitmapSource>? sharedSnapshotCache = null)
    {
        _ = sampler;
        _monitor = monitor;
        _preset = preset;
        _isDarkMode = isDarkMode;
        _snapshotCache = sharedSnapshotCache ?? new WindowSnapshotCache<BitmapSource>(24);

        // Gentle live refresh for non-minimized side-strip windows so thumbnails stay fresh & reflect resizes
        _liveRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _liveRefreshTimer.Tick += (_, _) => RefreshLiveThumbnailsAndSizes();
        _liveRefreshTimer.Start();
    }

    public void UpdateMonitorAndTheme(MonitorContext monitor, GlassOpacityPreset preset, bool isDarkMode)
    {
        if (_closed) return;
        _monitor = monitor;
        _preset = preset;
        _isDarkMode = isDarkMode;
        _lastSignature = string.Empty;
        UpdateWindows(_lastWindows, _lastForegroundHwnd, _lastMru);
    }

    public void UpdateWindows(IReadOnlyList<WindowInfo> windows, nint foregroundHwnd, IReadOnlyList<string>? mruGroupKeys = null)
    {
        if (_closed) return;
        _lastWindows = windows;
        _lastForegroundHwnd = foregroundHwnd;
        _lastMru = mruGroupKeys;

        RenderGroups(forceTextureRefresh: false);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _liveRefreshTimer.Stop();
        foreach (var card in _cardPool)
        {
            try { card.Close(); } catch { }
        }
        _cardPool.Clear();
    }

    private void RefreshLiveThumbnailsAndSizes()
    {
        if (_closed || _lastWindows.Count == 0) return;
        RenderGroups(forceTextureRefresh: true);
    }

    private void RenderGroups(bool forceTextureRefresh)
    {
        var groups = StageManagerCoordinator.BuildSideGroups(_lastWindows, _lastForegroundHwnd, maxGroups: MaxCards, mruGroupKeys: _lastMru);
        if (groups.Count == 0)
        {
            _lastSignature = string.Empty;
            foreach (var card in _cardPool) card.HideCard();
            return;
        }

        double dpi = _monitor.DpiScale > 0.25 ? _monitor.DpiScale : 1.0;
        double monLeft = _monitor.Bounds.Left / dpi;
        double monTop = _monitor.Bounds.Top / dpi;
        double monW = _monitor.Bounds.Width / dpi;
        double monH = _monitor.Bounds.Height / dpi;

        // Measure every group's primary window real dimensions so card sizes are authentically proportional!
        var windowSizes = new (double W, double H)[groups.Count];
        for (int i = 0; i < groups.Count; i++)
        {
            nint leadHwnd = groups[i].WindowHandles.Count > 0 ? groups[i].WindowHandles[0] : 0;
            windowSizes[i] = WindowThumbnailCapturer.GetVisualWindowSizeDip(leadHwnd, dpi, monW, monH);
        }

        var placements = StageManagerCoordinator.ComputeProportionalLayout(windowSizes, monTop, monW, monH);

        string sig = $"{_monitor.Bounds.Left},{_monitor.Bounds.Top},{_monitor.Bounds.Width},{_monitor.Bounds.Height},{_isDarkMode}|" +
                     string.Join("|", groups.Select((g, idx) =>
                         $"{g.GroupKey}:{(g.WindowHandles.Count > 0 ? g.WindowHandles[0] : 0)}:{g.WindowHandles.Count}:{(g.IsFlashing ? 1 : 0)}:{placements[idx].ThumbWidthDip:0}x{placements[idx].ThumbHeightDip:0}@{placements[idx].TopDip:0}"));

        if (!forceTextureRefresh && string.Equals(sig, _lastSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastSignature = sig;

        while (_cardPool.Count < groups.Count)
        {
            var card = new StageCardWindow();
            card.CardClicked += SwitchToGroup;
            _cardPool.Add(card);
        }

        double anchorLeft = monLeft + 18.0;
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            nint frontHwnd = group.WindowHandles.Count > 0 ? group.WindowHandles[0] : 0;
            nint backHwnd = group.WindowHandles.Count > 1 ? group.WindowHandles[1] : 0;

            BitmapSource? frontSnap = ResolveSnapshot(frontHwnd, forceLiveCapture: forceTextureRefresh);
            BitmapSource? backSnap = backHwnd != 0 ? ResolveSnapshot(backHwnd, forceLiveCapture: false) : null;

            _cardPool[i].Bind(group, anchorLeft, placements[i], _isDarkMode, frontSnap, backSnap);
        }

        for (int i = groups.Count; i < _cardPool.Count; i++)
        {
            _cardPool[i].HideCard();
        }
    }

    private BitmapSource? ResolveSnapshot(nint hwnd, bool forceLiveCapture)
    {
        if (hwnd == 0) return null;

        bool hasCached = _snapshotCache.TryGet(hwnd, out var cached);
        if (!hasCached || forceLiveCapture)
        {
            // Capture live only if window is currently non-minimized (otherwise keep cached pre-minimize snapshot!)
            var fresh = WindowThumbnailCapturer.CaptureThumbnail(hwnd, targetWidth: 380, targetHeight: 380);
            if (fresh is not null)
            {
                _snapshotCache.Put(hwnd, fresh);
                return fresh;
            }
        }

        return cached;
    }

    private void SwitchToGroup(StageAppGroup targetGroup, bool keepCurrentStage)
    {
        if (!keepCurrentStage && _lastForegroundHwnd != 0)
        {
            var fgInfo = _lastWindows.FirstOrDefault(w => w.Hwnd == _lastForegroundHwnd);
            string? fgKey = fgInfo is not null ? StageManagerCoordinator.ResolveGroupKey(fgInfo) : null;
            if (!string.IsNullOrEmpty(fgKey) && !string.Equals(fgKey, targetGroup.GroupKey, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var w in _lastWindows)
                {
                    if (string.Equals(StageManagerCoordinator.ResolveGroupKey(w), fgKey, StringComparison.OrdinalIgnoreCase)
                        && !w.IsMinimized)
                    {
                        // Capture crisp up-to-the-millisecond snapshot right before minimizing to the left strip!
                        var preMinSnap = WindowThumbnailCapturer.CaptureThumbnail(w.Hwnd, targetWidth: 380, targetHeight: 380);
                        if (preMinSnap is not null)
                        {
                            _snapshotCache.Put(w.Hwnd, preMinSnap);
                        }
                        ShowWindow(w.Hwnd, SW_MINIMIZE);
                    }
                }
            }
        }

        for (int i = targetGroup.WindowHandles.Count - 1; i >= 0; i--)
        {
            WindowTracker.ActivateWindow(targetGroup.WindowHandles[i]);
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);
}
