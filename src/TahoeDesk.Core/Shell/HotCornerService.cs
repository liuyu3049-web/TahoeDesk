using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using TahoeDesk.Core.Config;

namespace TahoeDesk.Core.Shell;

public enum ScreenCorner
{
    None,
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight
}

public readonly record struct HotCornerConfig(
    HotCornerAction TopLeft,
    HotCornerAction TopRight,
    HotCornerAction BottomLeft,
    HotCornerAction BottomRight,
    int DelayMs = 250)
{
    public bool HasAnyEnabled =>
        TopLeft != HotCornerAction.None
        || TopRight != HotCornerAction.None
        || BottomLeft != HotCornerAction.None
        || BottomRight != HotCornerAction.None;

    public HotCornerAction GetAction(ScreenCorner corner) => corner switch
    {
        ScreenCorner.TopLeft => TopLeft,
        ScreenCorner.TopRight => TopRight,
        ScreenCorner.BottomLeft => BottomLeft,
        ScreenCorner.BottomRight => BottomRight,
        _ => HotCornerAction.None
    };

    public static HotCornerConfig FromSettings(GlassSettings settings) => new(
        settings.HotCornerTopLeft,
        settings.HotCornerTopRight,
        settings.HotCornerBottomLeft,
        settings.HotCornerBottomRight,
        Math.Clamp(settings.HotCornerDelayMs, 50, 1500));
}

/// <summary>
/// Pure testable macOS Hot Corners state machine with dwell delay, hysteresis re-arm margin,
/// fullscreen suppression, and drag suppression (never fires while a mouse button is held).
/// </summary>
public sealed class HotCornerStateMachine
{
    public const int TriggerMarginPx = 6;
    public const int ExitHysteresisPx = 48;

    private ScreenCorner _dwellingCorner = ScreenCorner.None;
    private long _dwellStartMs;
    private ScreenCorner _firedCorner = ScreenCorner.None;

    public HotCornerAction Step(
        int cursorX,
        int cursorY,
        ScreenRect monitorBounds,
        HotCornerConfig config,
        bool isFullscreenActive,
        bool isMouseButtonDown,
        long nowMs)
    {
        if (!config.HasAnyEnabled || isFullscreenActive || isMouseButtonDown || monitorBounds.Width <= 0 || monitorBounds.Height <= 0)
        {
            _dwellingCorner = ScreenCorner.None;
            if (!IsInsideCorner(cursorX, cursorY, monitorBounds, _firedCorner, ExitHysteresisPx))
            {
                _firedCorner = ScreenCorner.None;
            }
            return HotCornerAction.None;
        }

        // Re-arm only after cursor moves clearly out of the previously fired corner
        if (_firedCorner != ScreenCorner.None)
        {
            if (IsInsideCorner(cursorX, cursorY, monitorBounds, _firedCorner, ExitHysteresisPx))
            {
                return HotCornerAction.None;
            }
            _firedCorner = ScreenCorner.None;
        }

        ScreenCorner hit = DetectCorner(cursorX, cursorY, monitorBounds, TriggerMarginPx);
        if (hit == ScreenCorner.None || config.GetAction(hit) == HotCornerAction.None)
        {
            _dwellingCorner = ScreenCorner.None;
            return HotCornerAction.None;
        }

        if (_dwellingCorner != hit)
        {
            _dwellingCorner = hit;
            _dwellStartMs = nowMs;
            return HotCornerAction.None;
        }

        if ((nowMs - _dwellStartMs) >= Math.Max(0, config.DelayMs))
        {
            _firedCorner = hit;
            _dwellingCorner = ScreenCorner.None;
            return config.GetAction(hit);
        }

        return HotCornerAction.None;
    }

    public void Reset()
    {
        _dwellingCorner = ScreenCorner.None;
        _firedCorner = ScreenCorner.None;
    }

    public static ScreenCorner DetectCorner(int x, int y, ScreenRect b, int margin)
    {
        bool left = x >= b.Left && x < b.Left + margin;
        bool right = x >= b.Right - margin && x <= b.Right;
        bool top = y >= b.Top && y < b.Top + margin;
        bool bottom = y >= b.Bottom - margin && y <= b.Bottom;

        if (top && left) return ScreenCorner.TopLeft;
        if (top && right) return ScreenCorner.TopRight;
        if (bottom && left) return ScreenCorner.BottomLeft;
        if (bottom && right) return ScreenCorner.BottomRight;
        return ScreenCorner.None;
    }

    private static bool IsInsideCorner(int x, int y, ScreenRect b, ScreenCorner corner, int margin)
    {
        return corner switch
        {
            ScreenCorner.TopLeft => x >= b.Left && x < b.Left + margin && y >= b.Top && y < b.Top + margin,
            ScreenCorner.TopRight => x >= b.Right - margin && x <= b.Right && y >= b.Top && y < b.Top + margin,
            ScreenCorner.BottomLeft => x >= b.Left && x < b.Left + margin && y >= b.Bottom - margin && y <= b.Bottom,
            ScreenCorner.BottomRight => x >= b.Right - margin && x <= b.Right && y >= b.Bottom - margin && y <= b.Bottom,
            _ => false
        };
    }
}

/// <summary>
/// Lightweight background Hot Corners watcher. Uses 0% CPU when all 4 corners are set to None.
/// </summary>
public sealed class HotCornerService : IDisposable
{
    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;

    private readonly HotCornerStateMachine _sm = new();
    private readonly object _gate = new();
    private Timer? _timer;
    private HotCornerConfig _config;
    private IReadOnlyList<ScreenRect> _monitorBounds = [];
    private bool _disposed;

    public event Action<HotCornerAction>? CornerTriggered;
    public Func<bool>? IsFullscreenProvider { get; set; }

    public void UpdateConfig(HotCornerConfig config, IReadOnlyList<ScreenRect> monitorBounds)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _config = config;
            _monitorBounds = monitorBounds;
            _sm.Reset();

            if (config.HasAnyEnabled && monitorBounds.Count > 0)
            {
                _timer ??= new Timer(OnTick, null, 80, 80);
                _timer.Change(80, 80);
            }
            else
            {
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
            }
        }
    }

    private void OnTick(object? state)
    {
        HotCornerAction fired = HotCornerAction.None;
        lock (_gate)
        {
            if (_disposed || !_config.HasAnyEnabled || _monitorBounds.Count == 0) return;
            if (!GetCursorPos(out POINT pt)) return;

            ScreenRect activeMon = _monitorBounds[0];
            foreach (var b in _monitorBounds)
            {
                if (pt.X >= b.Left && pt.X <= b.Right && pt.Y >= b.Top && pt.Y <= b.Bottom)
                {
                    activeMon = b;
                    break;
                }
            }

            bool mouseDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0
                || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0;
            bool fullscreen = IsFullscreenProvider?.Invoke() == true;

            fired = _sm.Step(pt.X, pt.Y, activeMon, _config, fullscreen, mouseDown, Environment.TickCount64);
        }

        if (fired != HotCornerAction.None)
        {
            try { CornerTriggered?.Invoke(fired); } catch { }
        }
    }

    public static void LockScreenNow()
    {
        try { LockWorkStation(); } catch { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockWorkStation();
}
