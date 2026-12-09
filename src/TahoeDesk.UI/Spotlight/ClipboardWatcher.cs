using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TahoeDesk.Core.Search;

namespace TahoeDesk.UI.Spotlight;

/// <summary>
/// Event-driven Win32 AddClipboardFormatListener watcher (0% idle CPU, zero polling).
/// Captures copied text, links, and compressed thumbnail PNGs into ClipboardHistoryStore.
/// </summary>
public sealed class ClipboardWatcher : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    private readonly ClipboardHistoryStore _store;
    private HwndSource? _hwndSource;
    private long _suppressUntilMs;
    private bool _enabled = true;
    private bool _disposed;

    public ClipboardWatcher(ClipboardHistoryStore store)
    {
        _store = store;
    }

    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public event Action? ImageCaptured;

    public void Start()
    {
        if (_disposed || _hwndSource is not null) return;

        var p = new HwndSourceParameters("TahoeDeskClipboardListener")
        {
            Width = 1,
            Height = 1,
            WindowStyle = 0,
            ParentWindow = new nint(-3) // HWND_MESSAGE
        };
        _hwndSource = new HwndSource(p);
        _hwndSource.AddHook(WndProc);
        AddClipboardFormatListener(_hwndSource.Handle);
    }

    public void SuppressBriefly(int ms = 600)
    {
        _suppressUntilMs = Environment.TickCount64 + ms;
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE && _enabled && Environment.TickCount64 >= _suppressUntilMs)
        {
            CaptureCurrentClipboardSafe();
        }
        return 0;
    }

    private void CaptureCurrentClipboardSafe()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                string text = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    _store.AddText(text);
                    return;
                }
            }

            if (Clipboard.ContainsImage())
            {
                var img = Clipboard.GetImage();
                if (img is not null && img.PixelWidth > 0 && img.PixelHeight > 0)
                {
                    int origW = img.PixelWidth;
                    int origH = img.PixelHeight;
                    // Force Bgr32 first so Win32 32bpp screenshot DIBs (whose alpha channel is often 0!) render opaque!
                    BitmapSource opaque = new FormatConvertedBitmap(img, PixelFormats.Bgr32, null, 0);
                    opaque.Freeze();
                    BitmapSource toEncode = opaque;
                    if (origW > 280 || origH > 280)
                    {
                        double scale = Math.Min(280.0 / origW, 280.0 / origH);
                        var scaled = new TransformedBitmap(opaque, new ScaleTransform(scale, scale));
                        scaled.Freeze();
                        toEncode = scaled;
                    }

                    // Encode PNG off the WPF UI thread so screenshots never cause UI hitching
                    var frozenSource = toEncode;
                    _ = Task.Run(() =>
                    {
                        try
                        {
                            using var ms = new MemoryStream();
                            var encoder = new PngBitmapEncoder();
                            encoder.Frames.Add(BitmapFrame.Create(frozenSource));
                            encoder.Save(ms);
                            if (ms.Length > 0 && ms.Length <= 180 * 1024)
                            {
                                _store.AddImage(ms.ToArray(), origW, origH);
                            }
                            ImageCaptured?.Invoke();
                        }
                        catch { }
                    });
                }
            }
        }
        catch
        {
            // Clipboard may momentarily be locked by another process
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwndSource is not null)
        {
            try { RemoveClipboardFormatListener(_hwndSource.Handle); } catch { }
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(nint hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(nint hwnd);
}
