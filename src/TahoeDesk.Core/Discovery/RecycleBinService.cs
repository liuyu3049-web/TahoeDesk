using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace TahoeDesk.Core.Discovery;

public sealed class RecycleBinService
{
    private const long CacheTtlMs = 10_000;
    private readonly object _gate = new();
    private RecycleBinStatus _cached = new(true, 0, 0);
    private long _lastQueryMs = -CacheTtlMs;

    /// <summary>
    /// Fast cached Recycle Bin status query (queries ONLY ready local fixed drives — ~0-2 ms instead of
    /// SHQueryRecycleBinW(null) which can stall 2-24 seconds scanning slow/disconnected network or USB drives).
    /// </summary>
    public RecycleBinStatus Query(bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        lock (_gate)
        {
            if (!forceRefresh && (now - _lastQueryMs) < CacheTtlMs)
            {
                return _cached;
            }
        }

        var fresh = QueryFixedDrivesInternal();
        lock (_gate)
        {
            _cached = fresh;
            _lastQueryMs = Environment.TickCount64;
        }
        return fresh;
    }

    public RecycleBinStatus GetCachedStatus()
    {
        lock (_gate) return _cached;
    }

    public void InvalidateCache()
    {
        lock (_gate) _lastQueryMs = -CacheTtlMs;
    }

    /// <summary>
    /// Empties the Recycle Bin on a dedicated STA thread (required by Windows Shell COM so the progress
    /// dialog / deletion starts instantaneously without 5-10s MTA-to-STA marshaling stalls or UI deadlocks).
    /// </summary>
    public void EmptyAsync(Action? onCompleted = null)
    {
        InvalidateCache();
        var t = new Thread(() =>
        {
            try
            {
                const uint SHERB_NOCONFIRMATION = 0x00000001;
                SHEmptyRecycleBinW(0, null, SHERB_NOCONFIRMATION);
            }
            catch { }
            finally
            {
                Query(forceRefresh: true);
                try { onCompleted?.Invoke(); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "TahoeDesk.EmptyRecycleBin"
        };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    public bool Empty(nint ownerHwnd)
    {
        InvalidateCache();
        const uint SHERB_NOCONFIRMATION = 0x00000001;
        int hr = SHEmptyRecycleBinW(ownerHwnd, null, SHERB_NOCONFIRMATION);
        return hr == 0 || Query(forceRefresh: true).IsEmpty;
    }

    public void Open()
    {
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
    }

    public static bool MoveFilesToRecycleBin(IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0) return false;
        var valid = new List<string>(paths.Count);
        foreach (string p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            {
                valid.Add(p);
            }
        }
        if (valid.Count == 0) return false;

        string doubleNullList = string.Join('\0', valid) + "\0\0";
        var op = new SHFILEOPSTRUCTW
        {
            wFunc = 0x0003 /* FO_DELETE */,
            pFrom = doubleNullList,
            fFlags = 0x0040 /* FOF_ALLOWUNDO */ | 0x0010 /* FOF_NOCONFIRMATION */ | 0x0004 /* FOF_SILENT */ | 0x0400 /* FOF_NOERRORUI */
        };
        return SHFileOperationW(ref op) == 0 && !op.fAnyOperationsAborted;
    }

    private static RecycleBinStatus QueryFixedDrivesInternal()
    {
        long totalItems = 0;
        long totalBytes = 0;
        bool queriedAny = false;

        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
                if (SHQueryRecycleBinW(drive.Name, ref info) == 0)
                {
                    queriedAny = true;
                    if (info.i64NumItems > 0) totalItems += info.i64NumItems;
                    if (info.i64Size > 0) totalBytes += info.i64Size;
                }
            }
        }
        catch { }

        if (!queriedAny)
        {
            var fallback = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            if (SHQueryRecycleBinW(@"C:\", ref fallback) == 0)
            {
                totalItems = Math.Max(0, fallback.i64NumItems);
                totalBytes = Math.Max(0, fallback.i64Size);
            }
        }

        return new RecycleBinStatus(totalItems == 0, totalItems, totalBytes);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public nint hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public nint hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    // x64 Windows shellapi.h uses default 8-byte packing (24 bytes total: 4 + 4 pad + 8 + 8).
    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBinW(nint hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);
}
