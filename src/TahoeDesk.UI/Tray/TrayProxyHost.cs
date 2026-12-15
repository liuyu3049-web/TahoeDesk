using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.Tray;

namespace TahoeDesk.UI.Tray;

public sealed record TrayDisplayItem(
    TrayIconRecord Record,
    BitmapSource? IconBitmap,
    bool IsFlashing = false,
    bool IsBlinkOffPhase = false);

public sealed record TrayFlashAlert(
    uint OwnerPid,
    string? ExePath,
    string AppName,
    string Tooltip,
    BitmapSource? Icon);

/// <summary>
/// Zero-injection, standard-user-privilege Win32 Shell_TrayWnd proxy host.
/// Intercepts Shell_NotifyIcon (dwData=1) and Shell_NotifyIconGetRect (dwData=3) via WM_COPYDATA,
/// forwards mirrored notifications asynchronously off the UI thread (preventing cross-process deadlocks with Wallpaper Engine / Explorer),
/// preserves last valid icon bitmaps across blank blink frames (preventing stuck black dots),
/// and cleanly restores all icons to Explorer via TaskbarCreated on Dispose.
/// </summary>
public sealed class TrayProxyHost : IDisposable
{
    private const string TrayClassName = "Shell_TrayWnd";
    private const string NotifyClassName = "TrayNotifyWnd";
    private const uint WM_COPYDATA = 0x004A;
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint MSGFLT_ALLOW = 1;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private static readonly nint HWND_TOPMOST = new(-1);
    private static readonly nint HWND_BROADCAST = new(0xFFFF);

    private static readonly ConcurrentDictionary<string, string> FriendlyExeNameCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly TrayIconRegistry _registry = new();
    private readonly Channel<(nint Target, nint DwData, nint SenderWParam, byte[] Payload)> _forwardChannel =
        Channel.CreateBounded<(nint, nint, nint, byte[])>(new BoundedChannelOptions(128)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly Dictionary<TrayIconKey, (long Revision, BitmapSource? Bitmap)> _bitmapCache = new();
    private readonly Dictionary<TrayIconKey, BitmapSource> _lastValidBitmaps = new();
    private readonly Dictionary<TrayIconKey, long> _iconFirstSeenTicks = new();
    private readonly Dictionary<TrayIconKey, ulong> _lastIconBitmapHash = new();
    private readonly Dictionary<TrayIconKey, long> _lastDistinctChangeTicks = new();
    private readonly Dictionary<TrayIconKey, int> _rapidDistinctChangeCount = new();
    private readonly Dictionary<TrayIconKey, long> _flashingUntilTicks = new();
    private readonly HashSet<TrayIconKey> _blinkOffKeys = new();
    private readonly WndProcDelegate _wndProcDelegate;
    private readonly DispatcherTimer _maintenanceTimer;
    private readonly uint _taskbarCreatedMsg;

    private nint _explorerTrayHwnd;
    private nint _proxyTrayHwnd;
    private nint _proxyNotifyHwnd;
    private bool _registeredTrayClass;
    private bool _registeredNotifyClass;
    private bool _started;
    private bool _proxyDestroyed;
    private bool _disposed;
    private long _selfBroadcastUntilTicks;
    private long _lastWallpaperEngineNotifyTicks = -60_000;
    private int _tickCounter;

    public TrayProxyHost()
    {
        _wndProcDelegate = ProxyWndProc;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        _maintenanceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(750) };
        _maintenanceTimer.Tick += (_, _) => RunMaintenanceTick();
        _ = Task.Run(ProcessForwardChannelAsync);
    }

    private async Task ProcessForwardChannelAsync()
    {
        try
        {
            await foreach (var (target, dwData, senderWParam, copiedPayload) in _forwardChannel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (_disposed) break;
                if (target == 0 || !IsWindow(target)) continue;
                var handle = GCHandle.Alloc(copiedPayload, GCHandleType.Pinned);
                try
                {
                    var copyCds = new COPYDATASTRUCT
                    {
                        dwData = dwData,
                        cbData = copiedPayload.Length,
                        lpData = handle.AddrOfPinnedObject()
                    };
                    SendMessageTimeoutCopyData(target, WM_COPYDATA, senderWParam, ref copyCds, SMTO_ABORTIFHUNG, 50, out _);
                }
                catch { }
                finally
                {
                    handle.Free();
                }
            }
        }
        catch { }
    }

    public event Action<IReadOnlyList<TrayDisplayItem>>? IconsChanged;
    public event Action<uint>? TrayIconFlashingDetected;
    public event Action<TrayFlashAlert>? TrayMessageAlertDetected;

    public bool IsSelfBroadcastActive => Environment.TickCount64 < _selfBroadcastUntilTicks;

    public void Start()
    {
        if (_started || _disposed) return;

        _explorerTrayHwnd = Win32TaskbarNative.FindExplorerPrimaryTaskbar();

        nint hInstance = GetModuleHandleW(null);
        _registeredTrayClass = RegisterWindowClass(TrayClassName, hInstance, _wndProcDelegate);
        _registeredNotifyClass = RegisterWindowClass(NotifyClassName, hInstance, DefWindowProcW);

        _proxyTrayHwnd = CreateWindowExW(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            TrayClassName,
            string.Empty,
            WS_POPUP,
            0, 0, 0, 0,
            0, 0, hInstance, 0);

        if (_proxyTrayHwnd == 0)
        {
            return;
        }

        _proxyNotifyHwnd = CreateWindowExW(
            0,
            NotifyClassName,
            string.Empty,
            WS_CHILD,
            0, 0, 0, 0,
            _proxyTrayHwnd, 0, hInstance, 0);

        ChangeWindowMessageFilterEx(_proxyTrayHwnd, WM_COPYDATA, MSGFLT_ALLOW, 0);
        SetWindowPos(_proxyTrayHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);

        _started = true;
        _maintenanceTimer.Start();

        // Delay the single startup TaskbarCreated notification by 650ms so SetTaskbarAutoHideState & RegisterTopAppBar
        // completely finish first — preventing Wallpaper Engine (cloneextensions64.dll) from receiving overlapping
        // desktop teardown + TaskbarCreated reloads at startup!
        var initialSync = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        initialSync.Tick += (_, _) =>
        {
            initialSync.Stop();
            if (!_disposed && !_proxyDestroyed)
            {
                EnsureProxyFirstInZOrder();
                BroadcastTaskbarCreated(isSelf: true);
            }
        };
        initialSync.Start();

        // One-shot follow-up at 2.8s ONLY for WPEEventWindow if Wallpaper Engine wasn't registered yet
        var wpFollowUp = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2800) };
        wpFollowUp.Tick += (_, _) =>
        {
            wpFollowUp.Stop();
            if (!_disposed && !_proxyDestroyed && !HasWallpaperEngineIconRegistered())
            {
                EnsureProxyFirstInZOrder();
                NotifyWallpaperEngineEventWindowOnce();
            }
        };
        wpFollowUp.Start();
    }

    /// <summary>
    /// Ensures TahoeDesk's proxy Shell_TrayWnd stays strictly ahead of Explorer's Shell_TrayWnd in Z-order
    /// so shell32!FindWindow("Shell_TrayWnd") ALWAYS delivers new/modified tray icons (WeChat, Wallpaper Engine, etc.) here first.
    /// </summary>
    public void EnsureProxyFirstInZOrder()
    {
        if (!_started || _disposed || _proxyDestroyed || _proxyTrayHwnd == 0) return;
        nint first = FindWindowExW(0, 0, TrayClassName, null);
        if (first != _proxyTrayHwnd)
        {
            SetWindowPos(_proxyTrayHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
        }
    }

    public void ResyncAllTrayIcons()
    {
        if (!_started || _disposed || _proxyDestroyed || _proxyTrayHwnd == 0) return;
        EnsureProxyFirstInZOrder();
        BroadcastTaskbarCreated(isSelf: true);
    }

    public IReadOnlySet<string> GetActiveTrayExecutablePaths()
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rec in _registry.GetVisibleIcons())
        {
            string? path = TryResolveOwnerExePath(rec.Key.OwnerHwnd);
            if (!string.IsNullOrWhiteSpace(path))
            {
                paths.Add(path);
            }
        }
        return paths;
    }

    /// <summary>
    /// Restores a background tray-resident app (such as WeChat closed with X) by simulating a tray click
    /// on its registered tray icon instead of launching a duplicate process/window.
    /// </summary>
    public bool TryActivateTrayAppByExePath(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        string targetNorm = exePath.Trim().TrimEnd('\\');

        TrayIconRecord? match = null;
        foreach (var rec in _registry.GetVisibleIcons())
        {
            string? ownerExe = TryResolveOwnerExePath(rec.Key.OwnerHwnd);
            if (!string.IsNullOrWhiteSpace(ownerExe)
                && string.Equals(ownerExe.Trim().TrimEnd('\\'), targetNorm, StringComparison.OrdinalIgnoreCase))
            {
                match = rec;
                break;
            }
        }

        if (match is null) return false;

        int sx = match.LastScreenRect.Width > 0 ? (match.LastScreenRect.Left + match.LastScreenRect.Right) / 2 : 1200;
        int sy = match.LastScreenRect.Height > 0 ? match.LastScreenRect.Bottom : 28;
        DispatchMouseAction(match, TrayMouseAction.LeftClick, sx, sy);
        return true;
    }

    private static readonly ConcurrentDictionary<uint, (string? Path, long CachedAtMs)> PidExePathCache = new();

    internal static string? TryResolveOwnerExePath(nint ownerHwnd)
    {
        if (ownerHwnd == 0 || !IsWindow(ownerHwnd)) return null;
        GetWindowThreadProcessId(ownerHwnd, out uint pid);
        if (pid == 0) return null;

        long now = Environment.TickCount64;
        if (PidExePathCache.TryGetValue(pid, out var cached) && (now - cached.CachedAtMs) < 120_000)
        {
            return cached.Path;
        }

        if (PidExePathCache.Count > 256) PidExePathCache.Clear();

        nint hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (hProc == 0)
        {
            PidExePathCache[pid] = (null, now);
            return null;
        }
        try
        {
            var sb = new System.Text.StringBuilder(520);
            int cap = sb.Capacity;
            string? path = QueryFullProcessImageNameW(hProc, 0, sb, ref cap) ? sb.ToString() : null;
            PidExePathCache[pid] = (path, now);
            return path;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public void HandleExternalExplorerRestart()
    {
        if (!_started || _disposed || _proxyDestroyed) return;
        _explorerTrayHwnd = Win32TaskbarNative.FindExplorerPrimaryTaskbar();
        if (_proxyTrayHwnd != 0)
        {
            SetWindowPos(_proxyTrayHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
            BroadcastTaskbarCreated(isSelf: true);
        }
    }

    public void UpdateIconScreenRect(TrayIconKey key, ScreenRect rectPx)
    {
        _registry.UpdateScreenRect(key, rectPx);
    }

    public IReadOnlyList<TrayDisplayItem> GetCurrentItems()
    {
        long now = Environment.TickCount64;
        var visible = _registry.GetVisibleIcons();
        var result = new List<TrayDisplayItem>(visible.Count);
        foreach (var rec in visible)
        {
            BitmapSource? bmp = null;
            if (_bitmapCache.TryGetValue(rec.Key, out var cached) && cached.Revision == rec.IconRevision && cached.Bitmap is not null)
            {
                bmp = cached.Bitmap;
            }
            else if (_lastValidBitmaps.TryGetValue(rec.Key, out var valid))
            {
                bmp = valid;
            }
            else
            {
                bmp = TrayIconBitmapConverter.ConvertFromHIcon(rec.IconHandle, rec.Key.OwnerHwnd);
                if (bmp is not null)
                {
                    _bitmapCache[rec.Key] = (rec.IconRevision, bmp);
                    _lastValidBitmaps[rec.Key] = bmp;
                }
            }

            bool isFlashing = _flashingUntilTicks.TryGetValue(rec.Key, out long until) && now < until;
            bool blinkOff = isFlashing && _blinkOffKeys.Contains(rec.Key);
            result.Add(new TrayDisplayItem(rec, bmp, isFlashing, blinkOff));
        }
        return result;
    }

    public void DispatchMouseAction(TrayIconRecord icon, TrayMouseAction action, int screenX, int screenY)
    {
        if (icon.Key.OwnerHwnd == 0 || !IsWindow(icon.Key.OwnerHwnd))
        {
            PruneDeadIcons();
            return;
        }

        // User interacted with this tray icon -> immediately clear any active blink state
        _flashingUntilTicks.Remove(icon.Key);
        _blinkOffKeys.Remove(icon.Key);

        GetWindowThreadProcessId(icon.Key.OwnerHwnd, out uint pid);
        if (pid != 0)
        {
            AllowSetForegroundWindow(pid);
        }
        SetForegroundWindow(icon.Key.OwnerHwnd);

        var packets = TrayWireProtocol.BuildCallbackPackets(icon, action, screenX, screenY);
        foreach (var pkt in packets)
        {
            PostMessageW(icon.Key.OwnerHwnd, pkt.Message, pkt.WParam, pkt.LParam);
        }
    }

    private nint ProxyWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_COPYDATA && lParam != 0)
        {
            return HandleCopyData(wParam, lParam);
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private nint HandleCopyData(nint wParam, nint lParam)
    {
        var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
        ulong dwData = unchecked((ulong)cds.dwData);

        if (dwData == TrayWireProtocol.CopyDataNotifyIcon && cds.lpData != 0 && cds.cbData >= 32 && cds.cbData <= 16384)
        {
            byte[] buffer = new byte[cds.cbData];
            Marshal.Copy(cds.lpData, buffer, 0, cds.cbData);

            if (TrayWireProtocol.TryParseNotifyIconCommand(buffer, out var cmd) && cmd is not null)
            {
                bool changed = _registry.ApplyCommand(cmd, out var updated);
                if (changed)
                {
                    if (cmd.Kind == TrayCommandKind.Delete && updated is not null)
                    {
                        _bitmapCache.Remove(updated.Key);
                        _lastValidBitmaps.Remove(updated.Key);
                        _iconFirstSeenTicks.Remove(updated.Key);
                        _lastIconBitmapHash.Remove(updated.Key);
                        _lastDistinctChangeTicks.Remove(updated.Key);
                        _rapidDistinctChangeCount.Remove(updated.Key);
                        _flashingUntilTicks.Remove(updated.Key);
                        _blinkOffKeys.Remove(updated.Key);
                    }
                    else if (updated is not null)
                    {
                        long nowTicks = Environment.TickCount64;
                        if (cmd.Kind == TrayCommandKind.Add || !_iconFirstSeenTicks.ContainsKey(updated.Key))
                        {
                            _iconFirstSeenTicks[updated.Key] = nowTicks;
                            _rapidDistinctChangeCount.Remove(updated.Key);
                        }

                        // 8-second startup/login grace window prevents WeChat/QQ/IM login icon initialization
                        // from firing false unread-message banners when there are zero unread messages!
                        bool pastLoginGrace = (nowTicks - _iconFirstSeenTicks[updated.Key]) >= 8000;
                        bool iconFlagSet = (cmd.Flags & NotifyIconFlags.Icon) != 0;

                        if (iconFlagSet || !_lastValidBitmaps.ContainsKey(updated.Key))
                        {
                            var bmp = TrayIconBitmapConverter.ConvertFromHIcon(
                                updated.IconHandle,
                                updated.Key.OwnerHwnd,
                                out bool isBlankFrame);

                            bool visualChanged = false;
                            if (bmp is not null)
                            {
                                ulong hash = ComputeQuickBitmapHash(bmp);
                                visualChanged = !_lastIconBitmapHash.TryGetValue(updated.Key, out ulong prevHash) || prevHash != hash;
                                _lastIconBitmapHash[updated.Key] = hash;
                                _bitmapCache[updated.Key] = (updated.IconRevision, bmp);
                                _lastValidBitmaps[updated.Key] = bmp;
                                _blinkOffKeys.Remove(updated.Key);
                            }
                            else if (isBlankFrame && _lastValidBitmaps.TryGetValue(updated.Key, out var kept))
                            {
                                // App swapped to blank/transparent icon to blink (e.g. WeChat/QQ/中建通 new message):
                                // keep the valid icon (NEVER turn into a black dot!) and show subtle blink phase!
                                _bitmapCache[updated.Key] = (updated.IconRevision, kept);
                                _blinkOffKeys.Add(updated.Key);
                                if (pastLoginGrace)
                                {
                                    _flashingUntilTicks[updated.Key] = nowTicks + 1600;
                                    NotifyOwnerPidFlashing(updated, kept);
                                }
                            }

                            // Only treat non-blank NIM_MODIFY icon updates as a real message flash when:
                            // (1) past the 8s login grace period, (2) the icon pixels ACTUALLY changed
                            // (ignoring WeChat repeatedly re-sending the exact same green icon!), AND
                            // (3) at least 2 distinct alternating frames occur within 1.2s (not a 1-time status change).
                            if (cmd.Kind == TrayCommandKind.Modify && iconFlagSet && cmd.OwnerHwnd != 0 && pastLoginGrace && visualChanged && !isBlankFrame)
                            {
                                if (_lastDistinctChangeTicks.TryGetValue(updated.Key, out long prevTicks) && (nowTicks - prevTicks) <= 1200)
                                {
                                    int count = _rapidDistinctChangeCount.TryGetValue(updated.Key, out int c) ? c + 1 : 1;
                                    _rapidDistinctChangeCount[updated.Key] = count;
                                    if (count >= 2)
                                    {
                                        _flashingUntilTicks[updated.Key] = nowTicks + 1600;
                                        if (!_blinkOffKeys.Add(updated.Key)) _blinkOffKeys.Remove(updated.Key);
                                        _lastValidBitmaps.TryGetValue(updated.Key, out var validIcon);
                                        NotifyOwnerPidFlashing(updated, bmp ?? validIcon);
                                    }
                                }
                                else
                                {
                                    _rapidDistinctChangeCount[updated.Key] = 0;
                                }
                                _lastDistinctChangeTicks[updated.Key] = nowTicks;
                            }
                        }
                    }

                    RaiseIconsChanged();
                }

                // Mirror asynchronously on background thread so ProxyWndProc returns in <0.1ms and NEVER deadlocks Wallpaper Engine / Explorer!
                ForwardCopyDataAsync(cds.dwData, wParam, buffer);
                return 1;
            }
        }
        else if (dwData == TrayWireProtocol.CopyDataIconRect && cds.lpData != 0 && cds.cbData >= 36 && cds.cbData <= 1024)
        {
            byte[] buffer = new byte[cds.cbData];
            Marshal.Copy(cds.lpData, buffer, 0, cds.cbData);

            if (TrayWireProtocol.TryParseRectQuery(buffer, out var query) && query is not null
                && _registry.TryGetIconRect(query.OwnerHwnd, query.IconId, query.GuidItem, out var rect))
            {
                return query.QueryKind == 1
                    ? TrayWireProtocol.PackScreenPoint(rect.Left, rect.Top)
                    : TrayWireProtocol.PackScreenPoint(rect.Right, rect.Bottom);
            }
        }

        // Transparently forward SHAppBarMessage (dwData == 0) and any unknown shell IPC directly to Explorer
        return ForwardToExplorer(WM_COPYDATA, wParam, lParam);
    }

    public void ClearFlashingForProcess(uint pid, string? exePath = null)
    {
        if (pid == 0 && string.IsNullOrWhiteSpace(exePath)) return;
        bool changed = false;
        var toClear = new List<TrayIconKey>();

        foreach (var key in _flashingUntilTicks.Keys)
        {
            GetWindowThreadProcessId(key.OwnerHwnd, out uint ownerPid);
            bool match = pid != 0 && ownerPid == pid;
            if (!match && !string.IsNullOrWhiteSpace(exePath))
            {
                string? ownerExe = TryResolveOwnerExePath(key.OwnerHwnd);
                if (!string.IsNullOrWhiteSpace(ownerExe)
                    && string.Equals(ownerExe, exePath, StringComparison.OrdinalIgnoreCase))
                {
                    match = true;
                }
            }
            if (match) toClear.Add(key);
        }

        foreach (var k in toClear)
        {
            _flashingUntilTicks.Remove(k);
            _blinkOffKeys.Remove(k);
            changed = true;
        }

        if (changed)
        {
            RaiseIconsChanged();
        }
    }

    private static ulong ComputeQuickBitmapHash(BitmapSource bmp)
    {
        try
        {
            int w = bmp.PixelWidth;
            int h = bmp.PixelHeight;
            if (w <= 0 || h <= 0) return 0;
            int stride = w * 4;
            var buf = new byte[stride * h];
            bmp.CopyPixels(buf, stride, 0);
            ulong hash = 14695981039346656037UL;
            // Sample every pixel (typically 16x16 or 32x32 = 1-4 KB, <0.01ms)
            for (int i = 0; i < buf.Length; i += 4)
            {
                // Quantize slightly to ignore 1-LSB rendering jitter while catching any real icon change
                ulong px = (uint)((buf[i] & 0xF0) | ((buf[i + 1] & 0xF0) << 8) | ((buf[i + 2] & 0xF0) << 16) | ((buf[i + 3] & 0xF0) << 24));
                hash ^= px;
                hash *= 1099511628211UL;
            }
            return hash;
        }
        catch
        {
            return 0;
        }
    }

    private void NotifyOwnerPidFlashing(TrayIconRecord rec, BitmapSource? icon)
    {
        nint ownerHwnd = rec.Key.OwnerHwnd;
        if (ownerHwnd == 0) return;
        GetWindowThreadProcessId(ownerHwnd, out uint ownerPid);
        if (ownerPid == 0) return;

        TrayIconFlashingDetected?.Invoke(ownerPid);

        if (TrayMessageAlertDetected is not null)
        {
            string? exePath = TryResolveOwnerExePath(ownerHwnd);
            string appName = ResolveFriendlyNameFromExe(exePath, rec.Tooltip);
            TrayMessageAlertDetected.Invoke(new TrayFlashAlert(ownerPid, exePath, appName, rec.Tooltip ?? string.Empty, icon));
        }
    }

    private static string ResolveFriendlyNameFromExe(string? exePath, string? tooltip)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string cached = FriendlyExeNameCache.GetOrAdd(exePath, static path =>
            {
                try
                {
                    var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                    if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
                    if (!string.IsNullOrWhiteSpace(vi.ProductName)) return vi.ProductName.Trim();
                }
                catch { }
                return System.IO.Path.GetFileNameWithoutExtension(path) ?? string.Empty;
            });
            if (!string.IsNullOrWhiteSpace(cached)) return cached;
        }

        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            int nl = tooltip.IndexOfAny(['\r', '\n']);
            return (nl > 0 ? tooltip[..nl] : tooltip).Trim();
        }

        return "新消息";
    }

    private void ForwardCopyDataAsync(nint dwData, nint senderWParam, byte[] copiedPayload)
    {
        if (_disposed || _proxyDestroyed) return;
        nint target = _explorerTrayHwnd;
        if (target == 0 || target == _proxyTrayHwnd) return;
        // Strict FIFO channel preserves NIM_ADD -> NIM_MODIFY -> NIM_DELETE ordering off the UI thread!
        _forwardChannel.Writer.TryWrite((target, dwData, senderWParam, copiedPayload));
    }

    private nint ForwardToExplorer(uint msg, nint wParam, nint lParam)
    {
        if (_explorerTrayHwnd == 0 || !IsWindow(_explorerTrayHwnd))
        {
            _explorerTrayHwnd = Win32TaskbarNative.FindExplorerPrimaryTaskbar();
        }

        if (_explorerTrayHwnd == 0 || _explorerTrayHwnd == _proxyTrayHwnd)
        {
            return 0;
        }

        return SendMessageTimeoutW(_explorerTrayHwnd, msg, wParam, lParam, SMTO_ABORTIFHUNG, 80, out nint result) != 0
            ? result
            : 0;
    }

    private void RunMaintenanceTick()
    {
        if (_disposed) return;

        EnsureProxyFirstInZOrder();

        bool uiNeedsRefresh = false;
        long now = Environment.TickCount64;

        // Expire any finished message-blink animations cleanly so icons ALWAYS return to full opacity!
        if (_flashingUntilTicks.Count > 0)
        {
            var expired = new List<TrayIconKey>();
            foreach (var (key, until) in _flashingUntilTicks)
            {
                if (now >= until) expired.Add(key);
            }
            foreach (var k in expired)
            {
                _flashingUntilTicks.Remove(k);
                _blinkOffKeys.Remove(k);
                uiNeedsRefresh = true;
            }
        }

        // Every ~3s (every 4 ticks), prune closed tray owners
        if ((++_tickCounter % 4) == 0)
        {
            if (PruneDeadIconsInternal())
            {
                uiNeedsRefresh = true;
            }
        }

        if (uiNeedsRefresh)
        {
            RaiseIconsChanged();
        }
    }

    private void PruneDeadIcons()
    {
        if (_disposed) return;
        if (PruneDeadIconsInternal())
        {
            RaiseIconsChanged();
        }
    }

    private bool PruneDeadIconsInternal()
    {
        if (!_registry.PruneDeadWindows(hwnd => IsWindow(hwnd))) return false;

        var alive = new HashSet<TrayIconKey>();
        foreach (var rec in _registry.GetVisibleIcons())
        {
            alive.Add(rec.Key);
        }

        var staleKeys = new List<TrayIconKey>();
        foreach (var key in _bitmapCache.Keys)
        {
            if (!alive.Contains(key)) staleKeys.Add(key);
        }
        foreach (var k in staleKeys)
        {
            _bitmapCache.Remove(k);
            _lastValidBitmaps.Remove(k);
            _iconFirstSeenTicks.Remove(k);
            _lastIconBitmapHash.Remove(k);
            _lastDistinctChangeTicks.Remove(k);
            _rapidDistinctChangeCount.Remove(k);
            _flashingUntilTicks.Remove(k);
            _blinkOffKeys.Remove(k);
        }
        return true;
    }

    private void RaiseIconsChanged()
    {
        IconsChanged?.Invoke(GetCurrentItems());
    }

    private void BroadcastTaskbarCreated(bool isSelf)
    {
        if (_taskbarCreatedMsg == 0) return;
        if (isSelf)
        {
            _selfBroadcastUntilTicks = Environment.TickCount64 + 600;
        }

        // Targeted async PostMessageW instead of blind HWND_BROADCAST:
        // Wallpaper Engine (wallpaper64/wallpaper32) has WPETrayWindow (callback target only), Default IME,
        // and WPEEventWindow (the actual TaskbarCreated listener that re-registers the tray icon!).
        // Earlier EnumWindows hit WPETrayWindow first and skipped WPEEventWindow! Targeting ONLY WPEEventWindow
        // once (and skipping whenever already registered or within cooldown) guarantees Wallpaper Engine ALWAYS
        // appears in TahoeDesk's tray without rapid-reload cloneextensions64.dll crashes!
        uint selfPid = (uint)Environment.ProcessId;
        long now = Environment.TickCount64;
        bool wallpaperAlreadyRegistered = isSelf && HasWallpaperEngineIconRegistered();
        bool skipWallpaper = isSelf && (wallpaperAlreadyRegistered || (now - _lastWallpaperEngineNotifyTicks) < 15_000);

        void ExecuteBroadcast()
        {
            bool notifiedWallpaper = false;
            var pidIsWallpaperCache = new Dictionary<uint, bool>();
            var clsBuf = new System.Text.StringBuilder(128);

            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == selfPid) return true;

                if (!pidIsWallpaperCache.TryGetValue(pid, out bool isWp))
                {
                    isWp = IsWallpaperEnginePid(pid);
                    pidIsWallpaperCache[pid] = isWp;
                }

                if (isWp)
                {
                    if (skipWallpaper) return true;

                    clsBuf.Clear();
                    int len = GetClassNameW(hwnd, clsBuf, clsBuf.Capacity);
                    string cls = len > 0 ? clsBuf.ToString() : string.Empty;
                    // Strictly target WPEEventWindow (the window that actually listens to TaskbarCreated and re-adds the tray icon)
                    if (!string.Equals(cls, "WPEEventWindow", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                    notifiedWallpaper = true;
                }

                PostMessageW(hwnd, _taskbarCreatedMsg, 0, 0);
                return true;
            }, 0);

            if (notifiedWallpaper)
            {
                _lastWallpaperEngineNotifyTicks = now;
            }
        }

        if (isSelf)
        {
            _ = Task.Run(ExecuteBroadcast);
        }
        else
        {
            // During shutdown (isSelf == false), broadcast synchronously so Explorer gets icons before exit
            ExecuteBroadcast();
        }
    }

    private void NotifyWallpaperEngineEventWindowOnce()
    {
        if (_taskbarCreatedMsg == 0) return;
        long now = Environment.TickCount64;
        if ((now - _lastWallpaperEngineNotifyTicks) < 15_000) return;
        nint wpEvent = FindWindowExW(0, 0, "WPEEventWindow", null);
        if (wpEvent != 0 && IsWindow(wpEvent))
        {
            _selfBroadcastUntilTicks = now + 400;
            _lastWallpaperEngineNotifyTicks = now;
            PostMessageW(wpEvent, _taskbarCreatedMsg, 0, 0);
        }
    }

    private bool HasWallpaperEngineIconRegistered()
    {
        foreach (var rec in _registry.GetVisibleIcons())
        {
            string? exe = TryResolveOwnerExePath(rec.Key.OwnerHwnd);
            if (!string.IsNullOrEmpty(exe)
                && (exe.EndsWith("wallpaper64.exe", StringComparison.OrdinalIgnoreCase)
                    || exe.EndsWith("wallpaper32.exe", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsWallpaperEnginePid(uint pid)
    {
        nint hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (hProc == 0) return false;
        try
        {
            var sb = new System.Text.StringBuilder(260);
            int cap = sb.Capacity;
            if (!QueryFullProcessImageNameW(hProc, 0, sb, ref cap)) return false;
            string path = sb.ToString();
            return path.EndsWith("wallpaper64.exe", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("wallpaper32.exe", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private static bool RegisterWindowClass(string className, nint hInstance, WndProcDelegate wndProc)
    {
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProc),
            hInstance = hInstance,
            lpszClassName = className
        };
        return RegisterClassExW(ref wc) != 0;
    }

    /// <summary>
    /// Destroys the proxy Shell_TrayWnd BEFORE restoring Explorer's taskbar so no app (such as Wallpaper Engine)
    /// ever sends messages to a half-disposed proxy during shutdown.
    /// </summary>
    public void DestroyProxyWindowOnly()
    {
        if (_proxyDestroyed) return;
        _proxyDestroyed = true;

        try { _maintenanceTimer.Stop(); } catch { }

        if (_proxyNotifyHwnd != 0)
        {
            DestroyWindow(_proxyNotifyHwnd);
            _proxyNotifyHwnd = 0;
        }
        if (_proxyTrayHwnd != 0)
        {
            DestroyWindow(_proxyTrayHwnd);
            _proxyTrayHwnd = 0;
        }

        nint hInstance = GetModuleHandleW(null);
        if (_registeredNotifyClass) { UnregisterClassW(NotifyClassName, hInstance); _registeredNotifyClass = false; }
        if (_registeredTrayClass) { UnregisterClassW(TrayClassName, hInstance); _registeredTrayClass = false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _forwardChannel.Writer.TryComplete();

        DestroyProxyWindowOnly();

        if (_started)
        {
            // Ask all running apps to cleanly re-register onto Explorer's already-restored native taskbar
            BroadcastTaskbarCreated(isSelf: false);
        }
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nint wParam, nint lParam);
    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct COPYDATASTRUCT
    {
        public nint dwData;
        public int cbData;
        public nint lpData;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeWindowMessageFilterEx(nint hWnd, uint message, uint action, nint pChangeFilterStruct);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendNotifyMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    private static extern nint SendMessageTimeoutCopyData(nint hWnd, uint msg, nint wParam, ref COPYDATASTRUCT lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(nint hWnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, int dwFlags, System.Text.StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
