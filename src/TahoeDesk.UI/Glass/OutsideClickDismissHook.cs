using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.UI.Glass;

/// <summary>
/// Zero-overhead popup outside-click &amp; Escape dismissal bridge multiplexed onto
/// LowLevelWinKeyHook's dedicated Win32 input-hook thread (never installs extra OS hooks on the WPF UI thread).
/// </summary>
public sealed class OutsideClickDismissHook : IDisposable
{
    private readonly Func<IEnumerable<nint>> _getAllowedHwnds;
    private readonly Action _onDismiss;
    private readonly Dispatcher _dispatcher;
    private readonly Action<int, int> _mouseHandler;
    private readonly Action _escapeHandler;
    private bool _started;

    public OutsideClickDismissHook(Func<IEnumerable<nint>> getAllowedHwnds, Action onDismiss)
    {
        _getAllowedHwnds = getAllowedHwnds;
        _onDismiss = onDismiss;
        _dispatcher = Dispatcher.CurrentDispatcher;
        _mouseHandler = OnGlobalMouseDown;
        _escapeHandler = OnGlobalEscape;
    }

    public void Start()
    {
        if (_started) return;
        _started = true;
        LowLevelWinKeyHook.RegisterDismissListener(_mouseHandler, _escapeHandler);
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        LowLevelWinKeyHook.UnregisterDismissListener(_mouseHandler, _escapeHandler);
    }

    public void Dispose() => Stop();

    private void OnGlobalMouseDown(int x, int y)
    {
        if (!_started) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (!_started) return;
            if (!IsPointInsideAnyAllowedHwnd(x, y))
            {
                _onDismiss();
            }
        });
    }

    private void OnGlobalEscape()
    {
        if (!_started) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (!_started) return;
            _onDismiss();
        });
    }

    private bool IsPointInsideAnyAllowedHwnd(int x, int y)
    {
        foreach (var hwnd in _getAllowedHwnds())
        {
            if (hwnd == 0) continue;
            if (GetWindowRect(hwnd, out RECT rc)
                && x >= rc.Left && x <= rc.Right
                && y >= rc.Top && y <= rc.Bottom)
            {
                return true;
            }
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
}
