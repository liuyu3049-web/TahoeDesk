using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Shell;

/// <summary>
/// Implements macOS-style title-bar double-click "Dock-safe zoom": fills the monitor below the top Menu Bar
/// while stopping cleanly above the bottom Dock capsule so the Dock stays visible and unobstructed.
/// Clicking the native top-right Maximize button keeps standard Windows SW_MAXIMIZE (covering the Dock and triggering Smart Auto-Hide).
/// </summary>
public sealed class DockSafeZoomManager
{
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_FRAMECHANGED = 0x0020;

    private readonly object _gate = new();
    private readonly Dictionary<nint, ScreenRect> _preZoomBounds = new();

    public static ScreenRect ComputeDockSafeVisibleRect(
        MonitorContext monitor,
        int topBarPx,
        int dockReservePx,
        ScreenRect? currentVisibleRect = null)
    {
        int top = Math.Max(monitor.WorkArea.Top, monitor.Bounds.Top + Math.Max(0, topBarPx));
        int bottom = Math.Max(top + 240, monitor.Bounds.Bottom - Math.Max(0, dockReservePx));
        bottom = Math.Min(bottom, monitor.Bounds.Bottom);

        // Preserve current horizontal position and width (macOS vertical zoom from MenuBar to Dock)
        int left = currentVisibleRect.HasValue && currentVisibleRect.Value.Width > 0
            ? currentVisibleRect.Value.Left
            : monitor.Bounds.Left;
        int right = currentVisibleRect.HasValue && currentVisibleRect.Value.Width > 0
            ? currentVisibleRect.Value.Right
            : monitor.Bounds.Right;

        return new ScreenRect(left, top, right, bottom);
    }

    public static ScreenRect ComputeOuterBoundsForVisibleTarget(
        ScreenRect targetVisible,
        ScreenRect currentWindowRect,
        ScreenRect currentExtendedFrameRect)
    {
        // Compensate for Windows 10/11 DWM invisible resize/shadow border insets (~7px L/R/B)
        // so the VISIBLE edges align pixel-flush with screen left/right, MenuBar bottom, and Dock top.
        int insetLeft = Math.Clamp(currentExtendedFrameRect.Left - currentWindowRect.Left, 0, 24);
        int insetTop = Math.Clamp(currentExtendedFrameRect.Top - currentWindowRect.Top, 0, 24);
        int insetRight = Math.Clamp(currentWindowRect.Right - currentExtendedFrameRect.Right, 0, 24);
        int insetBottom = Math.Clamp(currentWindowRect.Bottom - currentExtendedFrameRect.Bottom, 0, 24);

        return new ScreenRect(
            targetVisible.Left - insetLeft,
            targetVisible.Top - insetTop,
            targetVisible.Right + insetRight,
            targetVisible.Bottom + insetBottom);
    }

    public static bool IsApproximatelyRect(ScreenRect actual, ScreenRect target, int tolerancePx = 16)
    {
        return Math.Abs(actual.Left - target.Left) <= tolerancePx
            && Math.Abs(actual.Top - target.Top) <= tolerancePx
            && Math.Abs(actual.Right - target.Right) <= tolerancePx
            && Math.Abs(actual.Bottom - target.Bottom) <= tolerancePx;
    }

    public static bool IsVerticallyZoomed(ScreenRect actual, ScreenRect target, int tolerancePx = 18)
    {
        return Math.Abs(actual.Top - target.Top) <= tolerancePx
            && Math.Abs(actual.Bottom - target.Bottom) <= tolerancePx;
    }

    public bool ToggleZoom(nint hwnd, MonitorContext monitor, int topBarPx, int dockReservePx)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return false;

        if (!GetWindowRect(hwnd, out RECT rawWin)) return false;
        var winRect = new ScreenRect(rawWin.Left, rawWin.Top, rawWin.Right, rawWin.Bottom);
        var extRect = TryGetExtendedFrameBounds(hwnd, out var dwmRect) ? dwmRect : winRect;

        var targetVisible = ComputeDockSafeVisibleRect(monitor, topBarPx, dockReservePx, extRect);

        lock (_gate)
        {
            PruneClosedWindowsLocked();

            if (IsVerticallyZoomed(extRect, targetVisible, tolerancePx: 18)
                && _preZoomBounds.TryGetValue(hwnd, out var savedOuter))
            {
                _preZoomBounds.Remove(hwnd);
                // Restore original vertical position & height while keeping any horizontal move/width adjustment
                return SetWindowPos(
                    hwnd,
                    0,
                    winRect.Left,
                    savedOuter.Top,
                    Math.Max(200, winRect.Width),
                    Math.Max(160, savedOuter.Height),
                    SWP_NOZORDER | SWP_NOACTIVATE);
            }

            // Save current un-zoomed outer bounds before expanding vertically from MenuBar to Dock
            _preZoomBounds[hwnd] = winRect;
        }

        var targetOuter = ComputeOuterBoundsForVisibleTarget(targetVisible, winRect, extRect);
        return SetWindowPos(
            hwnd,
            0,
            winRect.Left,
            targetOuter.Top,
            Math.Max(200, winRect.Width),
            Math.Max(160, targetOuter.Height),
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    /// <summary>
    /// Converts a custom-chrome app's own titlebar double-click maximize (e.g. WeChat 4.0 Qt6 / WeCom 中建通)
    /// into the exact same macOS vertical Dock-safe zoom, preserving pre-click width & X position.
    /// </summary>
    public bool ApplyPostMaximizeVerticalZoom(
        nint hwnd,
        ScreenRect preClickOuterRect,
        MonitorContext monitor,
        int topBarPx,
        int dockReservePx)
    {
        if (hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd)) return false;

        // First undo the app's own SW_MAXIMIZE so we can cleanly apply exact vertical bounds
        if (IsZoomed(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        var currentWin = GetWindowRect(hwnd, out RECT rawWin)
            ? new ScreenRect(rawWin.Left, rawWin.Top, rawWin.Right, rawWin.Bottom)
            : preClickOuterRect;
        var currentExt = TryGetExtendedFrameBounds(hwnd, out var dwmRect) ? dwmRect : currentWin;

        // Compute the visible inset from the restored window so preClickOuterRect maps accurately to visible bounds
        int insetTop = Math.Clamp(currentExt.Top - currentWin.Top, 0, 24);
        int insetBottom = Math.Clamp(currentWin.Bottom - currentExt.Bottom, 0, 24);
        var preVisible = new ScreenRect(
            preClickOuterRect.Left,
            preClickOuterRect.Top + insetTop,
            preClickOuterRect.Right,
            preClickOuterRect.Bottom - insetBottom);

        var targetVisible = ComputeDockSafeVisibleRect(monitor, topBarPx, dockReservePx, preVisible);

        lock (_gate)
        {
            PruneClosedWindowsLocked();

            if (IsVerticallyZoomed(preVisible, targetVisible, tolerancePx: 20)
                && _preZoomBounds.TryGetValue(hwnd, out var savedOuter))
            {
                _preZoomBounds.Remove(hwnd);
                return SetWindowPos(
                    hwnd,
                    0,
                    preClickOuterRect.Left,
                    savedOuter.Top,
                    Math.Max(200, preClickOuterRect.Width),
                    Math.Max(160, savedOuter.Height),
                    SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            }

            _preZoomBounds[hwnd] = preClickOuterRect;
        }

        var targetOuter = ComputeOuterBoundsForVisibleTarget(targetVisible, currentWin, currentExt);
        return SetWindowPos(
            hwnd,
            0,
            preClickOuterRect.Left,
            targetOuter.Top,
            Math.Max(200, preClickOuterRect.Width),
            Math.Max(160, targetOuter.Height),
            SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
    }

    private void PruneClosedWindowsLocked()
    {
        if (_preZoomBounds.Count <= 24) return;
        var dead = new List<nint>();
        foreach (var kv in _preZoomBounds)
        {
            if (!IsWindow(kv.Key)) dead.Add(kv.Key);
        }
        foreach (var h in dead) _preZoomBounds.Remove(h);
    }

    private static bool TryGetExtendedFrameBounds(nint hwnd, out ScreenRect rect)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT rc, Marshal.SizeOf<RECT>()) == 0
            && rc.Right > rc.Left && rc.Bottom > rc.Top)
        {
            rect = new ScreenRect(rc.Left, rc.Top, rc.Right, rc.Bottom);
            return true;
        }
        rect = default;
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
}
