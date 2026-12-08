using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace TahoeDesk.Core.Discovery;

public sealed class IconExtractor
{
    private readonly ConcurrentDictionary<string, RawIconBitmap?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public RawIconBitmap? ExtractHighResIcon(string path, int targetPx = 128)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        string key = $"{path}|{targetPx}";
        return _cache.GetOrAdd(key, _ => ExtractInternal(path, targetPx));
    }

    /// <summary>
    /// Stateless extraction without retaining raw BGRA byte buffers in memory;
    /// preferred when the caller immediately converts to a shared frozen BitmapSource cache.
    /// </summary>
    public static RawIconBitmap? ExtractRaw(string path, int targetPx = 96)
    {
        return string.IsNullOrWhiteSpace(path) ? null : ExtractInternal(path, targetPx);
    }

    /// <summary>
    /// Checks whether a local .exe actually embeds at least one Win32 icon resource.
    /// Returns true for non-.exe targets (shell:AppsFolder, .lnk, folders) so normal shell extraction proceeds.
    /// </summary>
    public static bool HasEmbeddedExeIcon(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return true;
        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return true;
        try
        {
            return ExtractIconExW(path, -1, nint.Zero, nint.Zero, 0) > 0;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Extracts the live runtime window HICON (WM_GETICON / GCLP_HICON) for Win32/Java/Qt/Electron apps
    /// whose executable lacks an embedded Win32 icon resource and only sets its icon on the window at runtime.
    /// </summary>
    public static RawIconBitmap? ExtractWindowIconRaw(nint hwnd, int targetPx = 96)
    {
        if (hwnd == 0) return null;
        try
        {
            nint hIcon = 0;
            if (SendMessageTimeoutW(hwnd, WM_GETICON, ICON_BIG, 0, SMTO_ABORTIFHUNG, 120, out nint r1) != 0 && r1 != 0)
            {
                hIcon = r1;
            }
            if (hIcon == 0 && SendMessageTimeoutW(hwnd, WM_GETICON, ICON_SMALL2, 0, SMTO_ABORTIFHUNG, 120, out nint r2) != 0 && r2 != 0)
            {
                hIcon = r2;
            }
            if (hIcon == 0)
            {
                hIcon = GetClassLongPtrW(hwnd, GCLP_HICON);
            }
            if (hIcon == 0 && SendMessageTimeoutW(hwnd, WM_GETICON, ICON_SMALL, 0, SMTO_ABORTIFHUNG, 120, out nint r3) != 0 && r3 != 0)
            {
                hIcon = r3;
            }
            if (hIcon == 0)
            {
                hIcon = GetClassLongPtrW(hwnd, GCLP_HICONSM);
            }
            if (hIcon == 0) return null;

            return RenderHIconToBgra(hIcon, Math.Clamp(targetPx, 32, 128));
        }
        catch
        {
            return null;
        }
    }

    private static RawIconBitmap? RenderHIconToBgra(nint hIcon, int size)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0) return null;
        nint memDc = 0, hDib = 0, oldObj = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return null;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            hDib = CreateDIBSection(memDc, ref bmi, 0, out nint bits, 0, 0);
            if (hDib == 0 || bits == 0) return null;

            oldObj = SelectObject(memDc, hDib);
            if (!DrawIconEx(memDc, 0, 0, hIcon, size, size, 0, 0, DI_NORMAL))
            {
                return null;
            }

            int byteCount = size * size * 4;
            var pixels = new byte[byteCount];
            Marshal.Copy(bits, pixels, 0, byteCount);

            bool anyVisible = false;
            bool anyAlpha = false;
            for (int i = 0; i < byteCount; i += 4)
            {
                if (pixels[i + 3] > 0) { anyAlpha = true; anyVisible = true; break; }
                if (pixels[i] > 0 || pixels[i + 1] > 0 || pixels[i + 2] > 0) anyVisible = true;
            }
            if (!anyVisible) return null;

            if (!anyAlpha)
            {
                for (int i = 0; i < byteCount; i += 4)
                {
                    if (pixels[i] > 0 || pixels[i + 1] > 0 || pixels[i + 2] > 0)
                    {
                        pixels[i + 3] = 255;
                    }
                }
            }

            return IconBoundsNormalizer.TrimTransparentPadding(new RawIconBitmap(size, size, pixels));
        }
        finally
        {
            if (oldObj != 0 && memDc != 0) SelectObject(memDc, oldObj);
            if (hDib != 0) DeleteObject(hDib);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    private static RawIconBitmap? ExtractInternal(string path, int targetPx)
    {
        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            int hr = SHCreateItemFromParsingName(path, 0, ref iid, out IShellItemImageFactory? factory);
            if (hr != 0 || factory is null) return null;

            try
            {
                var size = new SIZE { cx = targetPx, cy = targetPx };
                bool isShellApp = path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
                hr = isShellApp
                    ? factory.GetImage(size, SIIGBF_BIGGERSIZEOK, out nint hBitmap)
                    : factory.GetImage(size, SIIGBF_BIGGERSIZEOK | SIIGBF_ICONONLY, out hBitmap);
                if (hr != 0 || hBitmap == 0)
                {
                    hr = factory.GetImage(size, SIIGBF_BIGGERSIZEOK, out hBitmap);
                }
                if (hr != 0 || hBitmap == 0)
                {
                    hr = factory.GetImage(size, 0, out hBitmap);
                }

                if (hr != 0 || hBitmap == 0) return null;
                try
                {
                    var raw = ReadHBitmapToBgra(hBitmap);
                    return raw is not null ? IconBoundsNormalizer.TrimTransparentPadding(raw) : null;
                }
                finally
                {
                    DeleteObject(hBitmap);
                }
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            return null;
        }
    }

    private static RawIconBitmap? ReadHBitmapToBgra(nint hBitmap)
    {
        if (GetObjectW(hBitmap, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
        {
            return null;
        }

        int width = bm.bmWidth;
        int height = bm.bmHeight;
        var pixels = new byte[width * height * 4];

        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        nint hdc = GetDC(0);
        try
        {
            int lines = GetDIBits(hdc, hBitmap, 0, (uint)height, pixels, ref bmi, 0);
            return lines > 0 ? new RawIconBitmap(width, height, pixels) : null;
        }
        finally
        {
            ReleaseDC(0, hdc);
        }
    }

    private const uint SIIGBF_BIGGERSIZEOK = 0x01;
    private const uint SIIGBF_ICONONLY = 0x04;
    private const uint WM_GETICON = 0x007F;
    private const nint ICON_SMALL = 0;
    private const nint ICON_BIG = 1;
    private const nint ICON_SMALL2 = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const int GCLP_HICON = -14;
    private const int GCLP_HICONSM = -34;
    private const uint DI_NORMAL = 0x0003;

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx; public int cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType;
        public int bmWidth;
        public int bmHeight;
        public int bmWidthBytes;
        public ushort bmPlanes;
        public ushort bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, uint flags, out nint phbm);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, ref Guid riid, out IShellItemImageFactory? ppv);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetObjectW(nint hgdiobj, int cbBuffer, out BITMAP lpvObject);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint ho);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hwnd, nint hdc);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, nint phiconLarge, nint phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint Msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll", EntryPoint = "GetClassLongPtrW")]
    private static extern nint GetClassLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint h);
}
