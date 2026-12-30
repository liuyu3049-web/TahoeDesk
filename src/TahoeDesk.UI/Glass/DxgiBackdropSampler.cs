using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TahoeDesk.Core.Glass;
using TahoeDesk.Core.Shell;
using SharpGen.Runtime;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D9;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace TahoeDesk.UI.Glass;

internal sealed class SharedGlassPipeline : IDisposable
{
    public required ID3D11VertexShader VertexShader { get; init; }
    public required ID3D11PixelShader BlurHPixelShader { get; init; }
    public required ID3D11PixelShader CompositePixelShader { get; init; }
    public required ID3D11SamplerState LinearSampler { get; init; }
    public required ID3D11Buffer ConstantBuffer { get; init; }

    public void Dispose()
    {
        ConstantBuffer.Dispose();
        LinearSampler.Dispose();
        CompositePixelShader.Dispose();
        BlurHPixelShader.Dispose();
        VertexShader.Dispose();
    }
}

public sealed class DxgiBackdropSampler : IBackdropSampler
{
    private sealed class OutputCaptureSlot : IDisposable
    {
        public required ScreenRect DesktopBounds { get; init; }
        public IDXGIOutputDuplication? Duplication { get; set; }
        public ID3D11Texture2D? Texture { get; set; }
        public ID3D11ShaderResourceView? Srv { get; set; }
        public ID3D11Texture2D? WallpaperTexture { get; set; }
        public ID3D11ShaderResourceView? WallpaperSrv { get; set; }
        public long FrameVersion { get; set; }
        public long LastGdiFallbackMs { get; set; }
        public long NextDuplicationRetryMs { get; set; }

        public void DisposeWallpaper()
        {
            WallpaperSrv?.Dispose();
            WallpaperTexture?.Dispose();
            WallpaperSrv = null;
            WallpaperTexture = null;
        }

        public void ReleaseDuplicationOnly()
        {
            try { Duplication?.Dispose(); } catch { }
            Duplication = null;
            Srv?.Dispose();
            Texture?.Dispose();
            Srv = null;
            Texture = null;
        }

        public void Dispose()
        {
            ReleaseDuplicationOnly();
            DisposeWallpaper();
        }
    }

    private const uint SPI_GETDESKWALLPAPER = 0x0073;
    private readonly DxgiSamplerStateMachine _stateMachine = new();
    private readonly object _gate = new();
    private readonly List<OutputCaptureSlot> _outputs = [];

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDirect3D9Ex? _d3d9;
    private IDirect3DDevice9Ex? _d3d9Device;
    private SharedGlassPipeline? _sharedPipeline;
    private bool _pipelineInitAttempted;
    private long _wallpaperVersion = 1;
    private bool _wallpaperDirty = true;
    private ID3D11Texture2D? _popupSnapshotTex;
    private ID3D11ShaderResourceView? _popupSnapshotSrv;
    private ScreenRect _popupSnapshotBounds;
    private long _popupSnapshotVersion = 10_000;
    private volatile bool _isWallpaperEngineRunning;
    private System.Threading.Timer? _wallpaperEnginePollTimer;
    private long _lastGpuRecoveryMs = -10_000;
    private int _deviceGeneration = 1;
    private bool _disposed;

    internal int DeviceGeneration => System.Threading.Volatile.Read(ref _deviceGeneration);

    internal static void LogDiag(string message)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TahoeDesk");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "glass_diag.log");
            if (File.Exists(path) && new FileInfo(path).Length > 32 * 1024)
            {
                File.WriteAllText(path, string.Empty);
            }
            File.AppendAllText(path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch { }
    }

    public event Action? WallpaperOrModeChanged;

    internal SharedGlassPipeline? GetOrCreateSharedGlassPipeline(uint constantBufferByteWidth)
    {
        lock (_gate)
        {
            if (_disposed || _device is null) return null;
            if (_sharedPipeline is not null) return _sharedPipeline;
            if (_pipelineInitAttempted) return null;
            _pipelineInitAttempted = true;

            try
            {
                string shaderPath = Path.Combine(AppContext.BaseDirectory, "Glass", "Shaders", "LiquidGlass.hlsl");
                if (!File.Exists(shaderPath)) return null;

                string hlsl = File.ReadAllText(shaderPath);
                var vsBlob = Compiler.Compile(hlsl, "VSMain", shaderPath, "vs_5_0");
                var psBlurBlob = Compiler.Compile(hlsl, "PSBlurH", shaderPath, "ps_5_0");
                var psCompBlob = Compiler.Compile(hlsl, "PSComposite", shaderPath, "ps_5_0");

                _sharedPipeline = new SharedGlassPipeline
                {
                    VertexShader = _device.CreateVertexShader(vsBlob.Span),
                    BlurHPixelShader = _device.CreatePixelShader(psBlurBlob.Span),
                    CompositePixelShader = _device.CreatePixelShader(psCompBlob.Span),
                    LinearSampler = _device.CreateSamplerState(new SamplerDescription
                    {
                        Filter = Filter.MinMagMipLinear,
                        AddressU = TextureAddressMode.Clamp,
                        AddressV = TextureAddressMode.Clamp,
                        AddressW = TextureAddressMode.Clamp
                    }),
                    ConstantBuffer = _device.CreateBuffer(new BufferDescription
                    {
                        ByteWidth = constantBufferByteWidth,
                        Usage = ResourceUsage.Default,
                        BindFlags = BindFlags.ConstantBuffer
                    })
                };
                return _sharedPipeline;
            }
            catch
            {
                return null;
            }
        }
    }

    public DxgiBackdropSampler()
    {
        TryInitializeDeviceAndDuplications();
        // Background zero-UI-stall probe for Wallpaper Engine (never runs Process.GetProcessesByName on WPF UI thread!)
        _wallpaperEnginePollTimer = new System.Threading.Timer(_ => RefreshWallpaperEngineStateBackground(), null, 50, 8000);
    }

    public bool IsWallpaperEngineRunning => _isWallpaperEngineRunning;

    public SamplerHealth Health => _stateMachine.Health;
    public int DesktopWidth => _outputs.Count > 0 ? _outputs[0].DesktopBounds.Width : 0;
    public int DesktopHeight => _outputs.Count > 0 ? _outputs[0].DesktopBounds.Height : 0;
    internal ID3D11Device? Device => _device;
    internal ID3D11DeviceContext? Context => _context;
    internal IDirect3DDevice9Ex? D3D9Device => _d3d9Device;

    public bool TryUpdateFrame()
    {
        return TryGetOutputForRect(new ScreenRect(0, 0, 1, 1), out _, out _, out _);
    }

    /// <summary>
    /// Re-enumerates DXGI desktop outputs after display hotplug, resolution/DPI change, or sleep/unlock resume.
    /// When <paramref name="recreateDevices"/> is true (e.g., external monitor hot-unplug on hybrid-GPU laptops),
    /// cleanly rebuilds D3D11 + D3D9Ex on the currently active primary GPU adapter.
    /// </summary>
    public void RefreshOutputs(bool recreateDevices = false)
    {
        lock (_gate)
        {
            if (_disposed) return;
            DisposeOutputsOnly();
            _popupSnapshotSrv?.Dispose();
            _popupSnapshotTex?.Dispose();
            _popupSnapshotSrv = null;
            _popupSnapshotTex = null;
            _wallpaperDirty = true;
            _wallpaperVersion++;

            bool deviceLost = _device is null || _context is null || _d3d9Device is null
                || _device.DeviceRemovedReason.Failure;
            if (recreateDevices || deviceLost)
            {
                DisposeGpuDevicesLocked();
                TryInitializeDeviceAndDuplications();
            }
            else
            {
                TryAcquireAllOutputs();
            }
        }
        WallpaperOrModeChanged?.Invoke();
    }

    private void DisposeGpuDevicesLocked()
    {
        _sharedPipeline?.Dispose();
        _sharedPipeline = null;
        _pipelineInitAttempted = false;
        _d3d9Device?.Dispose();
        _d3d9?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
        _d3d9Device = null;
        _d3d9 = null;
        _context = null;
        _device = null;
    }

    public void InvalidateWallpaper()
    {
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var o in _outputs) o.DisposeWallpaper();
            _wallpaperDirty = true;
            _wallpaperVersion++;
        }
        WallpaperOrModeChanged?.Invoke();
    }

    /// <summary>
    /// Captures an exact, zero-self-capture live screen snapshot right BEFORE a Popup opens (&lt; 2 ms).
    /// Guarantees Control Center, Menus, Calendar, Battery, and Tray popups ALWAYS blur the real live
    /// windows / Wallpaper Engine / night sky behind them with ZERO stale blue-over-white artifacts!
    /// </summary>
    public void CaptureLivePopupBackdrop(ScreenRect monitorBounds)
    {
        if (_disposed || monitorBounds.Width < 64 || monitorBounds.Height < 64) return;

        int dstW = Math.Clamp(monitorBounds.Width / 2, 320, 960);
        int dstH = Math.Clamp((int)Math.Round(dstW * (double)monitorBounds.Height / monitorBounds.Width), 180, 600);

        nint screenDc = GetDC(0);
        if (screenDc == 0) return;

        nint memDc = 0, dib = 0, oldBmp = 0;
        byte[]? pixels = null;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return;

            var bi = new BITMAPINFO
            {
                biSize = Marshal.SizeOf<BITMAPINFO>(),
                biWidth = dstW,
                biHeight = -dstH,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            dib = CreateDIBSection(screenDc, ref bi, 0, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return;

            oldBmp = SelectObject(memDc, dib);
            SetStretchBltMode(memDc, 4 /* HALFTONE */);
            if (!StretchBlt(memDc, 0, 0, dstW, dstH, screenDc, monitorBounds.Left, monitorBounds.Top, monitorBounds.Width, monitorBounds.Height, 0x00CC0020 /* SRCCOPY */))
            {
                return;
            }

            pixels = new byte[dstW * dstH * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
        }
        catch
        {
            return;
        }
        finally
        {
            if (oldBmp != 0 && memDc != 0) SelectObject(memDc, oldBmp);
            if (dib != 0) DeleteObject(dib);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }

        if (pixels is null) return;

        bool needsRecover = false;
        lock (_gate)
        {
            if (_disposed) return;
            needsRecover = _device is null || _d3d9Device is null || _device.DeviceRemovedReason.Failure || IsD3D9DeviceLostLocked();
        }
        if (needsRecover)
        {
            EnsureDevicesHealthyOrRecover(force: true);
        }

        lock (_gate)
        {
            if (_disposed || _device is null) return;
            _popupSnapshotSrv?.Dispose();
            _popupSnapshotTex?.Dispose();
            _popupSnapshotSrv = null;
            _popupSnapshotTex = null;

            try
            {
                var texDesc = new Texture2DDescription
                {
                    Width = (uint)dstW,
                    Height = (uint)dstH,
                    MipLevels = 1,
                    ArraySize = 1,
                    Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                    SampleDescription = new SampleDescription(1, 0),
                    Usage = ResourceUsage.Immutable,
                    BindFlags = BindFlags.ShaderResource,
                    CPUAccessFlags = CpuAccessFlags.None,
                    MiscFlags = ResourceOptionFlags.None
                };

                unsafe
                {
                    fixed (byte* ptr = pixels)
                    {
                        var initData = new SubresourceData((nint)ptr, (uint)(dstW * 4), 0);
                        _popupSnapshotTex = _device.CreateTexture2D(texDesc, new[] { initData });
                        _popupSnapshotSrv = _device.CreateShaderResourceView(_popupSnapshotTex);
                    }
                }
                _popupSnapshotBounds = monitorBounds;
                _popupSnapshotVersion++;
            }
            catch
            {
                _popupSnapshotSrv?.Dispose();
                _popupSnapshotTex?.Dispose();
                _popupSnapshotSrv = null;
                _popupSnapshotTex = null;
            }
        }
    }

    internal bool TryGetLivePopupBackdropForRect(
        ScreenRect surfaceRectPx,
        out ID3D11ShaderResourceView? srv,
        out ScreenRect outputBounds,
        out long frameVersion)
    {
        srv = null;
        outputBounds = default;
        frameVersion = 0;

        lock (_gate)
        {
            if (_disposed || _popupSnapshotSrv is null || _popupSnapshotBounds.Width <= 0) return false;
            int cx = (surfaceRectPx.Left + surfaceRectPx.Right) / 2;
            int cy = (surfaceRectPx.Top + surfaceRectPx.Bottom) / 2;
            if (cx < _popupSnapshotBounds.Left || cx >= _popupSnapshotBounds.Right
                || cy < _popupSnapshotBounds.Top || cy >= _popupSnapshotBounds.Bottom)
            {
                return false;
            }
            srv = _popupSnapshotSrv;
            outputBounds = _popupSnapshotBounds;
            frameVersion = _popupSnapshotVersion;
            return true;
        }
    }

    /// <summary>
    /// Returns the exact behind-the-Dock desktop wallpaper texture for standard Windows wallpapers
    /// (zero tooltip/icon/window smudge, pixel-accurate macOS Tahoe glass!). Returns false when
    /// Wallpaper Engine is running so the Dock switches to live DXGI same-Y flank sampling.
    /// </summary>
    internal bool TryGetWallpaperBackdropForRect(
        ScreenRect surfaceRectPx,
        out ID3D11ShaderResourceView? srv,
        out ScreenRect outputBounds,
        out long frameVersion)
    {
        srv = null;
        outputBounds = default;
        frameVersion = 0;

        lock (_gate)
        {
            if (_disposed || _device is null || _outputs.Count == 0) return false;
            if (IsWallpaperEngineActive()) return false;

            int cx = (surfaceRectPx.Left + surfaceRectPx.Right) / 2;
            int cy = (surfaceRectPx.Top + surfaceRectPx.Bottom) / 2;
            OutputCaptureSlot? slot = null;
            foreach (var candidate in _outputs)
            {
                var b = candidate.DesktopBounds;
                if (cx >= b.Left && cx < b.Right && cy >= b.Top && cy < b.Bottom)
                {
                    slot = candidate;
                    break;
                }
            }
            if (slot is null)
            {
                foreach (var candidate in _outputs)
                {
                    var b = candidate.DesktopBounds;
                    if (cx >= b.Left && cx < b.Right)
                    {
                        slot = candidate;
                        break;
                    }
                }
            }
            slot ??= _outputs[0];

            if (_wallpaperDirty || slot.WallpaperSrv is null)
            {
                TryBuildWallpaperTextureForSlot(slot);
                _wallpaperDirty = false;
            }

            if (slot.WallpaperSrv is not null)
            {
                srv = slot.WallpaperSrv;
                outputBounds = slot.DesktopBounds;
                frameVersion = -1000L - _wallpaperVersion; // Distinct negative namespace so switching to/from DXGI always redraws!
                return true;
            }

            return false;
        }
    }

    private bool IsWallpaperEngineActive() => _isWallpaperEngineRunning;

    private void RefreshWallpaperEngineStateBackground()
    {
        if (_disposed) return;
        bool running = DetectWallpaperEngineProcess();
        bool changed = running != _isWallpaperEngineRunning;
        _isWallpaperEngineRunning = running;

        if (changed)
        {
            lock (_gate)
            {
                if (_disposed) return;
                if (!running)
                {
                    // Release IDXGIOutputDuplication immediately so DWM regains full MPO/DirectFlip!
                    foreach (var o in _outputs) o.ReleaseDuplicationOnly();
                    _wallpaperDirty = true;
                }
                _wallpaperVersion++;
            }
            WallpaperOrModeChanged?.Invoke();
        }
    }

    private static bool DetectWallpaperEngineProcess()
    {
        // Fast native Toolhelp32 process-name scan (zero Process[] / thread-table allocations)
        nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == 0 || snap == new nint(-1)) return false;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snap, ref entry)) return false;
            do
            {
                if (string.Equals(entry.szExeFile, "wallpaper64.exe", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry.szExeFile, "wallpaper32.exe", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            } while (Process32NextW(snap, ref entry));
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    private void TryBuildWallpaperTextureForSlot(OutputCaptureSlot slot)
    {
        if (_device is null) return;
        slot.DisposeWallpaper();

        try
        {
            string? path = ResolveWallpaperFilePath();
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

            byte[] fileBytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (fs.Length <= 0 || fs.Length > 64 * 1024 * 1024) return;
                fileBytes = new byte[fs.Length];
                fs.ReadExactly(fileBytes);
            }

            using var ms = new MemoryStream(fileBytes, writable: false);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = ms;
            bmp.DecodePixelWidth = 640; // Visually identical after 22px Gaussian blur, 2.6x lower VRAM & decode RAM!
            bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();

            var bgra = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            int srcW = bgra.PixelWidth;
            int srcH = bgra.PixelHeight;
            if (srcW < 4 || srcH < 4) return;

            // Match Windows 11 "Fill" aspect-ratio center-crop for this exact monitor
            double monAspect = Math.Max(0.25, (double)slot.DesktopBounds.Width / Math.Max(1, slot.DesktopBounds.Height));
            double imgAspect = (double)srcW / srcH;
            int cropX = 0, cropY = 0, cropW = srcW, cropH = srcH;
            if (imgAspect > monAspect)
            {
                cropW = Math.Clamp((int)Math.Round(srcH * monAspect), 1, srcW);
                cropX = (srcW - cropW) / 2;
            }
            else if (imgAspect < monAspect)
            {
                cropH = Math.Clamp((int)Math.Round(srcW / monAspect), 1, srcH);
                cropY = (srcH - cropH) / 2;
            }

            int stride = cropW * 4;
            var pixels = new byte[stride * cropH];
            bgra.CopyPixels(new System.Windows.Int32Rect(cropX, cropY, cropW, cropH), pixels, stride, 0);

            var texDesc = new Texture2DDescription
            {
                Width = (uint)cropW,
                Height = (uint)cropH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };

            unsafe
            {
                fixed (byte* ptr = pixels)
                {
                    var initData = new SubresourceData((nint)ptr, (uint)stride, 0);
                    slot.WallpaperTexture = _device.CreateTexture2D(texDesc, new[] { initData });
                    slot.WallpaperSrv = _device.CreateShaderResourceView(slot.WallpaperTexture);
                }
            }
        }
        catch
        {
            slot.DisposeWallpaper();
        }
    }

    private bool TryCaptureSlotLiveGdiFallback(OutputCaptureSlot slot)
    {
        if (_device is null || slot.DesktopBounds.Width < 64 || slot.DesktopBounds.Height < 64) return false;

        long now = Environment.TickCount64;
        if (slot.WallpaperSrv is not null && (now - slot.LastGdiFallbackMs) < 350)
        {
            return true;
        }

        int dstW = Math.Clamp(slot.DesktopBounds.Width / 2, 320, 960);
        int dstH = Math.Clamp((int)Math.Round(dstW * (double)slot.DesktopBounds.Height / slot.DesktopBounds.Width), 180, 600);

        nint screenDc = GetDC(0);
        if (screenDc == 0) return slot.WallpaperSrv is not null;

        nint memDc = 0, dib = 0, oldBmp = 0;
        byte[]? pixels = null;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == 0) return slot.WallpaperSrv is not null;

            var bi = new BITMAPINFO
            {
                biSize = Marshal.SizeOf<BITMAPINFO>(),
                biWidth = dstW,
                biHeight = -dstH,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            };
            dib = CreateDIBSection(screenDc, ref bi, 0, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return slot.WallpaperSrv is not null;

            oldBmp = SelectObject(memDc, dib);
            SetStretchBltMode(memDc, 4 /* HALFTONE */);
            if (!StretchBlt(memDc, 0, 0, dstW, dstH, screenDc,
                slot.DesktopBounds.Left, slot.DesktopBounds.Top, slot.DesktopBounds.Width, slot.DesktopBounds.Height,
                0x00CC0020 /* SRCCOPY */))
            {
                return slot.WallpaperSrv is not null;
            }

            pixels = new byte[dstW * dstH * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
        }
        catch
        {
            return slot.WallpaperSrv is not null;
        }
        finally
        {
            if (oldBmp != 0 && memDc != 0) SelectObject(memDc, oldBmp);
            if (dib != 0) DeleteObject(dib);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }

        if (pixels is null) return slot.WallpaperSrv is not null;

        try
        {
            slot.DisposeWallpaper();
            var texDesc = new Texture2DDescription
            {
                Width = (uint)dstW,
                Height = (uint)dstH,
                MipLevels = 1,
                ArraySize = 1,
                Format = Vortice.DXGI.Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Immutable,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
                MiscFlags = ResourceOptionFlags.None
            };
            unsafe
            {
                fixed (byte* ptr = pixels)
                {
                    var initData = new SubresourceData((nint)ptr, (uint)(dstW * 4), 0);
                    slot.WallpaperTexture = _device.CreateTexture2D(texDesc, new[] { initData });
                    slot.WallpaperSrv = _device.CreateShaderResourceView(slot.WallpaperTexture);
                }
            }
            slot.LastGdiFallbackMs = now;
            slot.FrameVersion++;
            return slot.WallpaperSrv is not null;
        }
        catch
        {
            slot.DisposeWallpaper();
            return false;
        }
    }

    private static string? ResolveWallpaperFilePath()
    {
        try
        {
            var sb = new StringBuilder(512);
            if (SystemParametersInfoW(SPI_GETDESKWALLPAPER, (uint)sb.Capacity, sb, 0))
            {
                string p = sb.ToString().Trim('\0', ' ');
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
            }
        }
        catch { }

        string transcoded = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
        return File.Exists(transcoded) ? transcoded : null;
    }

    internal bool TryGetOutputForRect(
        ScreenRect surfaceRectPx,
        out ID3D11ShaderResourceView? srv,
        out ScreenRect outputBounds,
        out long frameVersion,
        bool preferCachedFrame = false)
    {
        srv = null;
        outputBounds = default;
        frameVersion = 0;

        lock (_gate)
        {
            if (_disposed) return false;

            if (_stateMachine.Health == SamplerHealth.FallbackDegraded)
            {
                if (!_stateMachine.ShouldRetryAcquire()) return false;
                if (_device is null || _d3d9Device is null || _device.DeviceRemovedReason.Failure || IsD3D9DeviceLostLocked())
                {
                    if (!EnsureDevicesHealthyOrRecoverLocked(force: true)) return false;
                }
                else if (!TryAcquireAllOutputs())
                {
                    return false;
                }
            }

            if (_outputs.Count == 0 || _device is null || _context is null)
            {
                _stateMachine.ReportAccessLost();
                return false;
            }

            int cx = (surfaceRectPx.Left + surfaceRectPx.Right) / 2;
            int cy = (surfaceRectPx.Top + surfaceRectPx.Bottom) / 2;
            OutputCaptureSlot? slot = null;
            foreach (var candidate in _outputs)
            {
                var b = candidate.DesktopBounds;
                if (cx >= b.Left && cx < b.Right && cy >= b.Top && cy < b.Bottom)
                {
                    slot = candidate;
                    break;
                }
            }
            if (slot is null)
            {
                foreach (var candidate in _outputs)
                {
                    var b = candidate.DesktopBounds;
                    if (cx >= b.Left && cx < b.Right)
                    {
                        slot = candidate;
                        break;
                    }
                }
            }
            slot ??= _outputs[0];

            // Overlay cards opening over the desktop prefer the already-captured clean pre-popup frame
            // so popups never sample themselves even without WDA_EXCLUDEFROMCAPTURE.
            if (preferCachedFrame && slot.Srv is not null)
            {
                srv = slot.Srv;
                outputBounds = slot.DesktopBounds;
                frameVersion = slot.FrameVersion;
                return true;
            }

            // Lazy on-demand IDXGIOutputDuplication: ONLY allocate DWM duplication ring buffers (~20-40 MB!)
            // when live DXGI capture is genuinely needed (e.g. Wallpaper Engine active).
            long nowTick = Environment.TickCount64;
            bool dupReady = slot.Duplication is not null;
            if (!dupReady && nowTick >= slot.NextDuplicationRetryMs)
            {
                dupReady = TryAttachDuplicationForSlot(slot);
                if (!dupReady)
                {
                    slot.NextDuplicationRetryMs = nowTick + 3000;
                }
            }

            if (!dupReady)
            {
                // When DXGI duplication is unavailable or contested (e.g. RustDesk, UU远程/GameViewer, OBS,
                // or secondary GPU virtual display), capture that monitor's live screen via GDI immediately
                // so the Dock & Widgets ALWAYS render real blurred Liquid Glass instead of transparent fallback!
                if (IsWallpaperEngineActive())
                {
                    if (TryCaptureSlotLiveGdiFallback(slot) && slot.WallpaperSrv is not null)
                    {
                        srv = slot.WallpaperSrv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = 100_000L + slot.FrameVersion;
                        return true;
                    }
                }
                else
                {
                    if (_wallpaperDirty || slot.WallpaperSrv is null)
                    {
                        TryBuildWallpaperTextureForSlot(slot);
                    }
                    if (slot.WallpaperSrv is not null)
                    {
                        srv = slot.WallpaperSrv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = -2000L - _wallpaperVersion;
                        return true;
                    }
                }
                _stateMachine.ReportAccessLost();
                return false;
            }

            IDXGIResource? desktopResource = null;
            try
            {
                uint timeoutMs = slot.Srv is null ? 4u : 0u;
                var hr = slot.Duplication!.AcquireNextFrame(timeoutMs, out OutduplFrameInfo frameInfo, out desktopResource);
                if (hr == Vortice.DXGI.ResultCode.WaitTimeout)
                {
                    if (slot.Srv is not null)
                    {
                        srv = slot.Srv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = slot.FrameVersion;
                        return true;
                    }
                    // Desktop is completely static (0 FPS, e.g. Wallpaper Engine paused behind a window at startup):
                    // seed immediately via live GDI capture so Dock & Widgets NEVER drop into opaque OnRender fallback!
                    if (TryCaptureSlotLiveGdiFallback(slot) && slot.WallpaperSrv is not null)
                    {
                        srv = slot.WallpaperSrv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = 100_000L + slot.FrameVersion;
                        return true;
                    }
                    return false;
                }

                if (hr.Failure || desktopResource is null)
                {
                    // Remote desktop (RustDesk / UU远程 GameViewer), UAC, or mode change often disconnects
                    // IDXGIOutputDuplication with DXGI_ERROR_ACCESS_LOST while the GPU device itself is healthy.
                    // Release ONLY this slot's duplication (3s retry cooldown) and immediately serve a live GDI
                    // frame on this exact tick so the Dock NEVER drops out of blurred Liquid Glass!
                    if (_device is null || _device.DeviceRemovedReason.Failure)
                    {
                        LogDiag($"AcquireNextFrame device removed: hr=0x{hr.Code:X8}");
                        HandleAccessLost();
                        return false;
                    }
                    slot.ReleaseDuplicationOnly();
                    slot.NextDuplicationRetryMs = Environment.TickCount64 + 3000;
                    if (TryCaptureSlotLiveGdiFallback(slot) && slot.WallpaperSrv is not null)
                    {
                        srv = slot.WallpaperSrv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = 100_000L + slot.FrameVersion;
                        return true;
                    }
                    HandleAccessLost();
                    return false;
                }

                // Pointer-only / uninitialized Frame 0 (zero desktop pixels presented yet):
                // NEVER copy an all-black uninitialized DXGI buffer into slot.Texture!
                if (frameInfo.AccumulatedFrames == 0 && frameInfo.LastPresentTime == 0)
                {
                    slot.Duplication.ReleaseFrame();
                    if (slot.Srv is not null)
                    {
                        srv = slot.Srv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = slot.FrameVersion;
                        return true;
                    }
                    if (TryCaptureSlotLiveGdiFallback(slot) && slot.WallpaperSrv is not null)
                    {
                        srv = slot.WallpaperSrv;
                        outputBounds = slot.DesktopBounds;
                        frameVersion = 100_000L + slot.FrameVersion;
                        return true;
                    }
                    return false;
                }

                using var frameTex = desktopResource.QueryInterface<ID3D11Texture2D>();
                var desc = frameTex.Description;
                EnsureSlotTexture(slot, (int)desc.Width, (int)desc.Height, desc.Format);

                if (slot.Texture is not null)
                {
                    _context.CopyResource(slot.Texture, frameTex);
                    slot.FrameVersion++;
                }

                slot.Duplication.ReleaseFrame();

                if (slot.Srv is not null)
                {
                    srv = slot.Srv;
                    outputBounds = slot.DesktopBounds;
                    frameVersion = slot.FrameVersion;
                    return true;
                }
                return false;
            }
            catch (SharpGenException ex)
            {
                if (_device is null || _device.DeviceRemovedReason.Failure)
                {
                    LogDiag($"AcquireNextFrame exception (device lost): {ex.Message}");
                    HandleAccessLost();
                    return false;
                }
                slot.ReleaseDuplicationOnly();
                slot.NextDuplicationRetryMs = Environment.TickCount64 + 3000;
                if (TryCaptureSlotLiveGdiFallback(slot) && slot.WallpaperSrv is not null)
                {
                    srv = slot.WallpaperSrv;
                    outputBounds = slot.DesktopBounds;
                    frameVersion = 100_000L + slot.FrameVersion;
                    return true;
                }
                HandleAccessLost();
                return false;
            }
            finally
            {
                desktopResource?.Dispose();
            }
        }
    }

    private void TryInitializeDeviceAndDuplications()
    {
        try
        {
            // 1. Initialize D3D9Ex FIRST and query Adapter 0's exact LUID so D3D11 is created on the
            //    EXACT SAME physical GPU adapter (critical on dual-GPU laptops after monitor unplug/replug!).
            _d3d9 = D3D9.Direct3DCreate9Ex();
            var pp = new Vortice.Direct3D9.PresentParameters
            {
                Windowed = true,
                SwapEffect = Vortice.Direct3D9.SwapEffect.Discard,
                BackBufferFormat = Vortice.Direct3D9.Format.A8R8G8B8,
                BackBufferWidth = 1,
                BackBufferHeight = 1,
                DeviceWindowHandle = GetDesktopWindow(),
                PresentationInterval = PresentInterval.Immediate
            };
            _d3d9Device = _d3d9.CreateDeviceEx(
                0,
                DeviceType.Hardware,
                GetDesktopWindow(),
                CreateFlags.HardwareVertexProcessing | CreateFlags.Multithreaded | CreateFlags.FpuPreserve,
                pp);

            IDXGIAdapter1? matchedAdapter = null;
            try
            {
                long d3d9Luid = _d3d9.GetAdapterLuid(0);
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? cand).Success && cand is not null; i++)
                {
                    var desc = cand.Description1;
                    long luidVal = ((long)desc.Luid.HighPart << 32) | (uint)desc.Luid.LowPart;
                    if (luidVal == d3d9Luid)
                    {
                        matchedAdapter = cand;
                        break;
                    }
                    cand.Dispose();
                }
            }
            catch { }

            var featureLevels = new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
            SharpGen.Runtime.Result hr;
            try
            {
                hr = matchedAdapter is not null
                    ? D3D11CreateDevice(matchedAdapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, featureLevels, out _device, out _context)
                    : D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels, out _device, out _context);
                if ((hr.Failure || _device is null || _context is null) && matchedAdapter is not null)
                {
                    hr = D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport, featureLevels, out _device, out _context);
                }
            }
            finally
            {
                matchedAdapter?.Dispose();
            }

            if (hr.Failure || _device is null || _context is null)
            {
                _stateMachine.ReportAccessLost();
                return;
            }

            System.Threading.Interlocked.Increment(ref _deviceGeneration);
            TryAcquireAllOutputs();
        }
        catch
        {
            _stateMachine.ReportAccessLost();
        }
    }

    private bool TryAcquireAllOutputs()
    {
        if (_device is null) return false;

        DisposeOutputsOnly();
        try
        {
            // Populate lightweight monitor bounds ONLY — defer IDXGIOutputDuplication until actually needed
            // so static-wallpaper setups use 0 bytes of DXGI Desktop Duplication ring-buffer RAM/VRAM!
            var monitors = MonitorContext.GetAllMonitors();
            foreach (var mon in monitors)
            {
                _outputs.Add(new OutputCaptureSlot { DesktopBounds = mon.Bounds });
            }

            if (_outputs.Count > 0)
            {
                _stateMachine.MarkAcquired();
                return true;
            }

            _stateMachine.ReportAccessLost();
            return false;
        }
        catch
        {
            _stateMachine.ReportAccessLost();
            return false;
        }
    }

    private bool TryAttachDuplicationForSlot(OutputCaptureSlot slot)
    {
        if (_device is null) return false;
        try
        {
            using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();

            uint idx = 0;
            while (adapter.EnumOutputs(idx, out IDXGIOutput output).Success && output is not null)
            {
                idx++;
                using (output)
                {
                    var desc = output.Description;
                    if (!desc.AttachedToDesktop) continue;
                    var coords = desc.DesktopCoordinates;
                    if (Math.Abs(coords.Left - slot.DesktopBounds.Left) <= 4
                        && Math.Abs(coords.Top - slot.DesktopBounds.Top) <= 4)
                    {
                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        slot.Duplication = output1.DuplicateOutput(_device);
                        return slot.Duplication is not null;
                    }
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private void EnsureSlotTexture(OutputCaptureSlot slot, int width, int height, Vortice.DXGI.Format format)
    {
        if (_device is null) return;
        if (slot.Texture is not null && slot.Texture.Description.Width == (uint)width && slot.Texture.Description.Height == (uint)height)
        {
            return;
        }

        slot.Srv?.Dispose();
        slot.Texture?.Dispose();

        var texDesc = new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.ShaderResource,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        };

        slot.Texture = _device.CreateTexture2D(texDesc);
        slot.Srv = _device.CreateShaderResourceView(slot.Texture);
    }

    /// <summary>
    /// Detects lost/reset D3D9Ex or D3D11 GPU devices (e.g. after Win+L lock, UAC secure desktop,
    /// monitor sleep/wake, or USB virtual display hotplug) and cleanly recreates them so Liquid Glass
    /// self-heals automatically instead of staying permanently stuck in flat fallback!
    /// </summary>
    public bool EnsureDevicesHealthyOrRecover(bool force = false)
    {
        bool needRecover;
        lock (_gate)
        {
            if (_disposed) return false;
            needRecover = force || _device is null || _context is null || _d3d9Device is null
                || _device.DeviceRemovedReason.Failure || IsD3D9DeviceLostLocked();
            if (!needRecover) return true;

            long now = Environment.TickCount64;
            if ((now - _lastGpuRecoveryMs) < 2500)
            {
                return _device is not null && _d3d9Device is not null;
            }
        }

        // Detach all WPF D3DImage backbuffers outside _gate first to prevent deadlock or milcore crash
        LiquidGlassSurface.BroadcastDeviceReset();

        lock (_gate)
        {
            return EnsureDevicesHealthyOrRecoverLocked(force: true);
        }
    }

    private bool EnsureDevicesHealthyOrRecoverLocked(bool force)
    {
        if (_disposed) return false;
        long now = Environment.TickCount64;
        if (!force && _device is not null && _context is not null && _d3d9Device is not null
            && !_device.DeviceRemovedReason.Failure && !IsD3D9DeviceLostLocked())
        {
            return true;
        }
        if ((now - _lastGpuRecoveryMs) < 2500)
        {
            return _device is not null && _d3d9Device is not null;
        }
        _lastGpuRecoveryMs = now;

        DisposeOutputsOnly();
        _popupSnapshotSrv?.Dispose();
        _popupSnapshotTex?.Dispose();
        _popupSnapshotSrv = null;
        _popupSnapshotTex = null;
        _wallpaperDirty = true;
        _wallpaperVersion++;

        DisposeGpuDevicesLocked();
        TryInitializeDeviceAndDuplications();
        return _device is not null && _d3d9Device is not null;
    }

    private bool IsD3D9DeviceLostLocked()
    {
        if (_d3d9Device is null) return true;
        try
        {
            _d3d9Device.CheckDeviceState(0);
            return false;
        }
        catch (SharpGenException ex)
        {
            // S_PRESENT_OCCLUDED (0x08760878) is normal during lock/occluded state; DEVICELOST/DEVICEREMOVED/MODE_CHANGED require recreate
            return ex.HResult != 0x08760878;
        }
        catch
        {
            return true;
        }
    }

    private void HandleAccessLost()
    {
        DisposeOutputsOnly();
        _stateMachine.ReportAccessLost();
    }

    private void DisposeOutputsOnly()
    {
        foreach (var o in _outputs) o.Dispose();
        _outputs.Clear();
    }

    public void Dispose()
    {
        try { _wallpaperEnginePollTimer?.Dispose(); } catch { }
        _wallpaperEnginePollTimer = null;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeOutputsOnly();
            _popupSnapshotSrv?.Dispose();
            _popupSnapshotTex?.Dispose();
            _popupSnapshotSrv = null;
            _popupSnapshotTex = null;
            DisposeGpuDevicesLocked();
        }
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(nint hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
        public int bmiColors;
    }

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(nint hdc);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint iUsage, out nint ppvBits, nint hSection, uint dwOffset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hdc, nint hgdiobj);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint hObject);

    [DllImport("gdi32.dll")]
    private static extern int SetStretchBltMode(nint hdc, int mode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, int rop);

    [DllImport("user32.dll")]
    private static extern nint GetDesktopWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, StringBuilder pvParam, uint fWinIni);
}
