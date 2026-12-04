using System;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Shell;

/// <summary>
/// Zero-injection Windows Desktop icon visibility toggler ("Pure Desktop" mode).
/// Uses Explorer's standard SHELLDLL_DefView WM_COMMAND (0x7402) identical to right-click -> View -> Show desktop icons.
/// </summary>
public static class DesktopIconService
{
    private const uint WM_COMMAND = 0x0111;
    private const nint IDM_TOGGLE_DESKTOP_ICONS = 0x7402;

    public static bool AreDesktopIconsVisible()
    {
        nint listView = FindDesktopListView();
        return listView != 0 && IsWindowVisible(listView);
    }

    /// <summary>
    /// Toggles desktop icons visibility and returns the new visible state (true = icons shown, false = pure hidden desktop).
    /// </summary>
    public static bool ToggleDesktopIcons()
    {
        nint defView = FindShellDefView();
        if (defView == 0) return true;

        SendMessageW(defView, WM_COMMAND, IDM_TOGGLE_DESKTOP_ICONS, 0);
        return AreDesktopIconsVisible();
    }

    private static nint FindDesktopListView()
    {
        nint defView = FindShellDefView();
        return defView == 0 ? 0 : FindWindowExW(defView, 0, "SysListView32", "FolderView");
    }

    private static nint FindShellDefView()
    {
        nint progman = FindWindowW("Progman", null);
        if (progman != 0)
        {
            nint defView = FindWindowExW(progman, 0, "SHELLDLL_DefView", null);
            if (defView != 0) return defView;
        }

        nint found = 0;
        EnumWindows((hwnd, _) =>
        {
            nint dv = FindWindowExW(hwnd, 0, "SHELLDLL_DefView", null);
            if (dv != 0)
            {
                found = dv;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint msg, nint wParam, nint lParam);
}
