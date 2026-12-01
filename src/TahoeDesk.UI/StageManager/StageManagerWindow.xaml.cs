using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Shell;
using TahoeDesk.UI.Glass;

namespace TahoeDesk.UI.StageManager;

/// <summary>
/// Authentic macOS Stage Manager left-edge workspace strip coordinator.
/// Manages a lightweight pool of up to 5 independent floating macOS Tahoe GPU Liquid Glass cards
/// (<see cref="StageCardWindow"/>) separated by true transparent desktop gaps, each rendering
/// a real 60fps GPU zero-copy DwmRegisterThumbnail live preview (including minimized and secondary-monitor windows).
/// </summary>
public sealed class StageManagerWindow
{
    private const int SW_MINIMIZE = 6;
    private const int MaxCards = 5;
    private const double CardHeightDip = 114;

    private readonly List<StageCardWindow> _cardPool = new(MaxCards);
    private readonly DxgiBackdropSampler? _sampler;
    private MonitorContext _monitor;
    private bool _isDarkMode;
    private GlassOpacityPreset _preset;
    private nint _lastForegroundHwnd;
    private IReadOnlyList<WindowInfo> _lastWindows = [];
    private IReadOnlyList<string>? _lastMru;
    private string _lastSignature = string.Empty;
    private bool _closed;

    public StageManagerWindow(MonitorContext monitor, DxgiBackdropSampler? sampler, GlassOpacityPreset preset, bool isDarkMode)
    {
        _monitor = monitor;
        _sampler = sampler;
        _preset = preset;
        _isDarkMode = isDarkMode;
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

        var groups = StageManagerCoordinator.BuildSideGroups(windows, foregroundHwnd, maxGroups: MaxCards, mruGroupKeys: mruGroupKeys);
        string sig = $"{_monitor.Bounds.Left},{_monitor.Bounds.Top},{_monitor.Bounds.Height},{_isDarkMode},{_preset}|" +
                     string.Join("|", groups.Select(g => $"{g.GroupKey}:{(g.WindowHandles.Count > 0 ? g.WindowHandles[0] : 0)}:{g.WindowHandles.Count}:{(g.IsFlashing ? 1 : 0)}"));
        if (string.Equals(sig, _lastSignature, StringComparison.Ordinal))
        {
            return;
        }
        _lastSignature = sig;

        if (groups.Count == 0)
        {
            foreach (var card in _cardPool) card.HideCard();
            return;
        }

        double monLeft = _monitor.Bounds.Left / _monitor.DpiScale;
        double monTop = _monitor.Bounds.Top / _monitor.DpiScale;
        double monH = _monitor.Bounds.Height / _monitor.DpiScale;
        double usableH = Math.Max(200, monH - 120); // keep clear of top menu bar and bottom dock
        double gapDip = groups.Count > 1 && (groups.Count * CardHeightDip + (groups.Count - 1) * 12) > usableH ? 8 : 12;
        double totalH = groups.Count * CardHeightDip + Math.Max(0, groups.Count - 1) * gapDip;
        double startTop = Math.Max(monTop + 38, monTop + (monH - totalH) * 0.45);
        double cardLeft = monLeft + 10;

        while (_cardPool.Count < groups.Count)
        {
            var card = new StageCardWindow(_sampler);
            card.CardClicked += SwitchToGroup;
            _cardPool.Add(card);
        }

        for (int i = 0; i < groups.Count; i++)
        {
            double top = startTop + i * (CardHeightDip + gapDip);
            _cardPool[i].Bind(groups[i], cardLeft, top, _isDarkMode, _preset);
        }

        for (int i = groups.Count; i < _cardPool.Count; i++)
        {
            _cardPool[i].HideCard();
        }
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        foreach (var card in _cardPool)
        {
            try { card.Close(); } catch { }
        }
        _cardPool.Clear();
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
