using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TahoeDesk.Core.Shell;

/// <summary>
/// Zero-injection File Explorer & Desktop active selection resolver for macOS-style Spacebar QuickLook.
/// Uses standard COM Shell.Application and verifies the user is not typing in a rename/search input box.
/// </summary>
public static class ExplorerSelectionService
{
    public static bool IsExplorerOrDesktopForeground(out nint foregroundHwnd, out bool isDesktop)
    {
        foregroundHwnd = GetForegroundWindow();
        isDesktop = false;
        if (foregroundHwnd == 0) return false;

        string cls = GetClassNameSafe(foregroundHwnd);
        bool isExplorer = string.Equals(cls, "CabinetWClass", StringComparison.OrdinalIgnoreCase);
        isDesktop = string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase)
            || string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase);

        if (!isExplorer && !isDesktop) return false;

        // Guard: never hijack Space while renaming a file or typing in Explorer search/address bar!
        uint tid = GetWindowThreadProcessId(foregroundHwnd, out _);
        var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(tid, ref gui))
        {
            if (gui.hwndFocus != 0)
            {
                string focusCls = GetClassNameSafe(gui.hwndFocus);
                if (focusCls.Contains("Edit", StringComparison.OrdinalIgnoreCase)
                    || focusCls.Contains("Search", StringComparison.OrdinalIgnoreCase)
                    || focusCls.Contains("TextBox", StringComparison.OrdinalIgnoreCase)
                    || focusCls.Contains("ComboBox", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            if (gui.hwndCaret != 0)
            {
                string caretCls = GetClassNameSafe(gui.hwndCaret);
                if (caretCls.Contains("Edit", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Must be called on an STA thread (e.g. WPF UI thread). Returns the primary selected file/folder path if any.
    /// </summary>
    public static string? TryGetSelectedPathOnSta(nint foregroundHwnd, bool isDesktop)
    {
        object? shellObj = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return null;
            shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null) return null;

            dynamic shell = shellObj;
            dynamic windows = shell.Windows();

            if (isDesktop)
            {
                // SWC_DESKTOP = 0x08, SWFO_NEEDDISPATCH = 0x01
                object loc = 0;
                object empty = Type.Missing;
                int desktopHwnd = 0;
                dynamic? desktopWin = windows.FindWindowSW(ref loc, ref empty, 8, ref desktopHwnd, 1);
                if (desktopWin is not null)
                {
                    string? p = ExtractFirstSelectedPath(desktopWin.Document);
                    if (!string.IsNullOrEmpty(p)) return p;
                }
                return null;
            }

            int count = (int)windows.Count;
            long targetHwnd = foregroundHwnd.ToInt64();
            for (int i = 0; i < count; i++)
            {
                dynamic? win = windows.Item(i);
                if (win is null) continue;
                long winHwnd = 0;
                try { winHwnd = (long)win.HWND; } catch { continue; }
                if (winHwnd == targetHwnd)
                {
                    return ExtractFirstSelectedPath(win.Document);
                }
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (shellObj is not null)
            {
                try { Marshal.ReleaseComObject(shellObj); } catch { }
            }
        }

        return null;
    }

    private static string? ExtractFirstSelectedPath(dynamic? document)
    {
        if (document is null) return null;
        try
        {
            dynamic selected = document.SelectedItems();
            int selCount = (int)selected.Count;
            if (selCount <= 0) return null;

            dynamic item = selected.Item(0);
            string? path = item?.Path as string;
            if (!string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            {
                return path;
            }
        }
        catch { }

        return null;
    }

    private static string GetClassNameSafe(nint hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString(0, len) : string.Empty;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);
}
