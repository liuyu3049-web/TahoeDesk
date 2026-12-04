using System;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Shell;

/// <summary>
/// Zero-overhead Win32 GetLastInputInfo idle time query for StandBy Clock Screen Saver.
/// </summary>
public static class IdleMonitorService
{
    public static TimeSpan GetIdleTime()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;

        uint tickNow = unchecked((uint)Environment.TickCount);
        uint elapsedMs = unchecked(tickNow - info.dwTime);
        return TimeSpan.FromMilliseconds(elapsedMs);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
}
