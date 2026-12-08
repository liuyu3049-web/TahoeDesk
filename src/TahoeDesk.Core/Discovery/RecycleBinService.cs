using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Discovery;

public sealed class RecycleBinService
{
    public RecycleBinStatus Query()
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        if (SHQueryRecycleBinW(null, ref info) == 0)
        {
            return new RecycleBinStatus(info.i64NumItems == 0, info.i64NumItems, info.i64Size);
        }
        return new RecycleBinStatus(true, 0, 0);
    }

    public bool Empty(nint ownerHwnd)
    {
        const uint SHERB_NOCONFIRMATION = 0x00000001;
        int hr = SHEmptyRecycleBinW(ownerHwnd, null, SHERB_NOCONFIRMATION);
        return hr == 0 || Query().IsEmpty;
    }

    public void Open()
    {
        Process.Start(new ProcessStartInfo("explorer.exe", "shell:RecycleBinFolder") { UseShellExecute = true });
    }

    public static bool MoveFilesToRecycleBin(System.Collections.Generic.IReadOnlyList<string> paths)
    {
        if (paths is null || paths.Count == 0) return false;
        var valid = new System.Collections.Generic.List<string>(paths.Count);
        foreach (string p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p) && (System.IO.File.Exists(p) || System.IO.Directory.Exists(p)))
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

    // Note: x64 Windows shellapi.h uses default 8-byte packing (24 bytes total: 4 + 4 pad + 8 + 8).
    // Explicit Pack = 4 produced 20 bytes on x64, causing SHQueryRecycleBinW to fail with E_INVALIDARG!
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
