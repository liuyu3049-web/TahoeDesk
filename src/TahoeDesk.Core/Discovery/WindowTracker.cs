using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using TahoeDesk.Core.Shell;

namespace TahoeDesk.Core.Discovery;

public sealed class WindowTracker : IWindowTracker
{
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    private const uint EVENT_OBJECT_CREATE = 0x8000;
    private const uint EVENT_OBJECT_DESTROY = 0x8001;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const uint EVENT_OBJECT_HIDE = 0x8003;
    private const uint EVENT_OBJECT_NAMECHANGE = 0x800C;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_CLOAKED = 14;
    private const uint GW_OWNER = 4;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> DisplayNameCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (string ExePath, string? Aumid, long CachedAtMs)> ProcessIdentityCache = new();

    private readonly uint _selfProcessId = (uint)Environment.ProcessId;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, byte> _flashingPids = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _flashingExes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<nint> _hooks = [];
    private WinEventDelegate? _hookDelegate;
    private bool _started;

    public bool IsForegroundProcessOrExe(uint pid, string? exePath = null)
    {
        nint fg = GetForegroundWindow();
        if (fg == 0 || IsIconic(fg)) return false;
        GetWindowThreadProcessId(fg, out uint fgPid);
        if (fgPid == 0) return false;
        if (pid != 0 && fgPid == pid) return true;

        string? targetExe = !string.IsNullOrWhiteSpace(exePath) ? exePath : (pid != 0 ? QueryProcessPath(pid) : null);
        if (string.IsNullOrWhiteSpace(targetExe)) return false;
        string fgExe = QueryProcessPath(fgPid);
        return !string.IsNullOrWhiteSpace(fgExe) && string.Equals(fgExe, targetExe, StringComparison.OrdinalIgnoreCase);
    }

    public bool MarkWindowFlashing(nint hwnd)
    {
        if (hwnd == 0) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _selfProcessId) return false;
        return MarkProcessFlashing(pid);
    }

    public bool MarkProcessFlashing(uint pid, string? exePath = null)
    {
        if (pid == 0 || pid == _selfProcessId) return false;

        string? resolvedExe = !string.IsNullOrWhiteSpace(exePath) ? exePath : QueryProcessPath(pid);
        // Never mark an app flashing while the user is actively viewing its foreground window!
        if (IsForegroundProcessOrExe(pid, resolvedExe))
        {
            ClearProcessFlashing(pid, resolvedExe);
            return false;
        }

        bool added = _flashingPids.TryAdd(pid, 1);
        if (!string.IsNullOrWhiteSpace(resolvedExe))
        {
            if (_flashingExes.TryAdd(resolvedExe, 1)) added = true;
        }

        if (added)
        {
            WindowsChanged?.Invoke();
        }
        return added;
    }

    public bool ClearProcessFlashing(uint pid, string? exePath = null)
    {
        bool removed = pid != 0 && _flashingPids.TryRemove(pid, out _);
        string? resolvedExe = !string.IsNullOrWhiteSpace(exePath) ? exePath : (pid != 0 ? QueryProcessPath(pid) : null);
        if (!string.IsNullOrWhiteSpace(resolvedExe))
        {
            if (_flashingExes.TryRemove(resolvedExe, out _)) removed = true;

            // Also clear any sibling PIDs from the same multi-process app (e.g. Weixin.exe 5 processes, cscec.exe)
            foreach (uint p in _flashingPids.Keys)
            {
                string otherExe = QueryProcessPath(p);
                if (!string.IsNullOrWhiteSpace(otherExe)
                    && string.Equals(otherExe, resolvedExe, StringComparison.OrdinalIgnoreCase))
                {
                    if (_flashingPids.TryRemove(p, out _)) removed = true;
                }
            }
        }

        if (removed)
        {
            WindowsChanged?.Invoke();
        }
        return removed;
    }

    public bool HasFlashingForProcessOrExe(uint pid, string? exePath = null)
    {
        if (pid != 0 && _flashingPids.ContainsKey(pid)) return true;
        if (!string.IsNullOrWhiteSpace(exePath) && _flashingExes.ContainsKey(exePath)) return true;
        if (pid != 0)
        {
            string resolved = QueryProcessPath(pid);
            if (!string.IsNullOrWhiteSpace(resolved) && _flashingExes.ContainsKey(resolved)) return true;
        }
        return false;
    }

    public event Action? WindowsChanged;
    public event Action<ForegroundWindowInfo>? ForegroundChanged;
    public event Action<nint>? WindowMinimizing;
    public event Action? TaskbarShownDetected;

    public void Start()
    {
        if (_started) return;
        _started = true;
        _hookDelegate = OnWinEvent;

        // Subscribe ONLY to system-level foreground/move/minimize WinEvents (top-level create/destroy/redraw
        // come from RegisterShellHookWindow in MenuBarWindow -> >99% reduction in cross-process UI-thread message floods!)
        RegisterHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND);
        RegisterHook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND);
        RegisterHook(EVENT_SYSTEM_MINIMIZESTART, EVENT_SYSTEM_MINIMIZEEND);
    }

    public void NotifyShellWindowEvent(bool foregroundChanged = false)
    {
        if (!_started) return;
        if (foregroundChanged)
        {
            var fg = GetForegroundWindowInfo();
            ForegroundChanged?.Invoke(fg);
        }
        WindowsChanged?.Invoke();
    }

    public void Stop()
    {
        if (!_started) return;
        _started = false;
        foreach (var h in _hooks)
        {
            if (h != 0) UnhookWinEvent(h);
        }
        _hooks.Clear();
        _hookDelegate = null;
    }

    public void Dispose() => Stop();

    public readonly record struct VisibleWindowBounds(
        ScreenRect Bounds,
        bool IsMaximized,
        bool HasCaption = true,
        bool IsCaptureOverlay = false);

    /// <summary>
    /// Identifies screenshot / screen-capture / remote-desktop overlay windows that should never collapse
    /// TahoeDesk's MenuBar or Dock when active.
    /// </summary>
    public static bool IsKnownCaptureOverlay(string className, string processName, bool isTopmost = false)
    {
        if (!string.IsNullOrEmpty(className))
        {
            if (className.Contains("Screenshot", StringComparison.OrdinalIgnoreCase)
                || className.Contains("ScreenClip", StringComparison.OrdinalIgnoreCase)
                || className.Contains("Snipping", StringComparison.OrdinalIgnoreCase)
                || className.Contains("ScreenCapture", StringComparison.OrdinalIgnoreCase)
                || className.Contains("CaptureOverlay", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (!string.IsNullOrEmpty(processName))
        {
            if (processName.Equals("ScreenClippingHost", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("SnippingTool", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("Snipaste", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("PixPin", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("ShareX", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("FSCapture", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("Greenshot", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("Flameshot", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("PicPick", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // WeChat 4.0 (Weixin Qt6), WeChat 3.x, QQ, DingTalk, Feishu, WXWork use topmost borderless windows
            // for their built-in screenshot tools (e.g. Alt+A / Ctrl+Alt+A) without "Screenshot" in the Qt class name.
            if (isTopmost && (processName.Equals("Weixin", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("WeChat", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("QQ", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("DingTalk", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("Feishu", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("Lark", StringComparison.OrdinalIgnoreCase)
                || processName.Equals("WXWork", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ultra-lightweight bounds enumeration for per-monitor fullscreen/maximize checks:
    /// zero disk I/O and only checks process name in the rare case of a large borderless window.
    /// </summary>
    public IReadOnlyList<VisibleWindowBounds> GetVisibleWindowBounds()
    {
        var result = new List<VisibleWindowBounds>(16);
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == _selfProcessId) return true;

            int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
            // Ignore tool windows, non-activating HUDs, and click-through transparent overlays
            // (used by remote desktop host border/cursor overlays and screenshot annotations)
            if ((exStyle & WS_EX_TOOLWINDOW) != 0
                || (exStyle & WS_EX_NOACTIVATE) != 0
                || (exStyle & WS_EX_TRANSPARENT) != 0)
            {
                return true;
            }

            if (GetWindow(hwnd, GW_OWNER) != 0 && (exStyle & WS_EX_APPWINDOW) == 0) return true;
            if (IsCloaked(hwnd)) return true;

            string className = GetClassName(hwnd);
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
            {
                return true;
            }

            if (GetWindowRect(hwnd, out RECT rc))
            {
                int w = rc.Right - rc.Left;
                int h = rc.Bottom - rc.Top;
                if (w > 40 && h > 40)
                {
                    int style = GetWindowLongW(hwnd, GWL_STYLE);
                    bool hasCaption = (style & WS_CAPTION) == WS_CAPTION;
                    bool isCaptureOverlay = false;

                    // Only inspect process name for large borderless windows (0 overhead during normal usage)
                    if (!hasCaption && w >= 800 && h >= 500)
                    {
                        string procName = string.Empty;
                        string exe = QueryProcessPath(pid);
                        if (!string.IsNullOrEmpty(exe))
                        {
                            procName = Path.GetFileNameWithoutExtension(exe);
                        }
                        isCaptureOverlay = IsKnownCaptureOverlay(className, procName, isTopmost: (exStyle & WS_EX_TOPMOST) != 0);
                    }

                    result.Add(new VisibleWindowBounds(
                        new ScreenRect(rc.Left, rc.Top, rc.Right, rc.Bottom),
                        IsZoomed(hwnd),
                        hasCaption,
                        isCaptureOverlay));
                }
            }
            return true;
        }, 0);
        return result;
    }

    public IReadOnlyList<WindowInfo> GetTopLevelWindows()
    {
        var result = new List<WindowInfo>();
        EnumWindows((hwnd, _) =>
        {
            if (TryBuildWindowInfo(hwnd, out var info) && info is not null)
            {
                result.Add(info);
            }
            return true;
        }, 0);
        return result;
    }

    public ForegroundWindowInfo GetForegroundWindowInfo()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0)
        {
            return new ForegroundWindowInfo(0, 0, string.Empty, string.Empty, new(0, 0, 0, 0), false, false);
        }

        string className = GetClassName(hwnd);
        string title = GetWindowTitle(hwnd);
        GetWindowThreadProcessId(hwnd, out uint pid);
        var (effectivePid, exePath, shellAppName) = ResolveEffectiveAppIdentity(hwnd, pid, className);
        string procName = !string.IsNullOrWhiteSpace(shellAppName)
            ? shellAppName
            : (string.IsNullOrEmpty(exePath) ? string.Empty : Path.GetFileNameWithoutExtension(exePath));
        GetWindowRect(hwnd, out RECT rc);
        bool minimized = IsIconic(hwnd);
        bool maximized = IsZoomed(hwnd);
        bool cloaked = IsCloaked(hwnd);
        return new ForegroundWindowInfo(hwnd, effectivePid, className, procName, new(rc.Left, rc.Top, rc.Right, rc.Bottom), minimized, cloaked, title, maximized);
    }

    public static nint GetCurrentForegroundHwnd() => GetForegroundWindow();

    public static bool IsWindowTopmost(nint hwnd)
        => hwnd != 0 && IsWindow(hwnd) && (GetWindowLongW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;

    public static bool IsWindowMinimized(nint hwnd) => hwnd != 0 && IsWindow(hwnd) && IsIconic(hwnd);

    public static bool IsValidWindow(nint hwnd) => hwnd != 0 && IsWindow(hwnd);

    public static bool IsWindowOwnedByExecutable(nint hwnd, string? exePath)
    {
        if (hwnd == 0 || string.IsNullOrWhiteSpace(exePath) || !IsWindow(hwnd)) return false;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return false;
        string className = GetClassName(hwnd);
        var (_, actual, _) = ResolveEffectiveAppIdentity(hwnd, pid, className);
        return !string.IsNullOrWhiteSpace(actual) && string.Equals(actual, exePath, StringComparison.OrdinalIgnoreCase);
    }

    public static bool MinimizeWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        if (IsIconic(hwnd)) return true;
        return ShowWindow(hwnd, 6 /* SW_MINIMIZE */);
    }

    public static bool ActivateWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;

        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, 9 /* SW_RESTORE */);
            if (IsIconic(hwnd))
            {
                SendMessageTimeoutW(hwnd, 0x0112 /* WM_SYSCOMMAND */, (nint)0xF120 /* SC_RESTORE */, 0, 0x0002 /* SMTO_ABORTIFHUNG */, 150, out _);
            }
        }
        else if (!IsWindowVisible(hwnd))
        {
            ShowWindow(hwnd, 5 /* SW_SHOW */);
        }

        // Fast path: try direct activation first without merging input queues via AttachThreadInput!
        AllowSetForegroundWindow(unchecked((uint)-1));
        BringWindowToTop(hwnd);
        if (SetForegroundWindow(hwnd))
        {
            return true;
        }

        // Only use AttachThreadInput as fallback if NEITHER foreground nor target thread is hung
        if (IsHungAppWindow(hwnd)) return false;

        uint curTid = GetCurrentThreadId();
        nint fgHwnd = GetForegroundWindow();
        bool fgHung = fgHwnd != 0 && IsHungAppWindow(fgHwnd);
        uint fgTid = (fgHwnd != 0 && !fgHung) ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
        uint targetTid = GetWindowThreadProcessId(hwnd, out _);

        bool attachedFg = false;
        bool attachedTarget = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
            {
                attachedFg = AttachThreadInput(curTid, fgTid, true);
            }
            if (targetTid != 0 && targetTid != curTid && targetTid != fgTid)
            {
                attachedTarget = AttachThreadInput(curTid, targetTid, true);
            }

            AllowSetForegroundWindow(unchecked((uint)-1));
            BringWindowToTop(hwnd);
            bool ok = SetForegroundWindow(hwnd);
            if (!ok)
            {
                ShowWindow(hwnd, IsIconic(hwnd) ? 9 : 5);
                ok = SetForegroundWindow(hwnd);
            }
            return ok;
        }
        finally
        {
            if (attachedTarget) AttachThreadInput(curTid, targetTid, false);
            if (attachedFg) AttachThreadInput(curTid, fgTid, false);
        }
    }

    private void RegisterHook(uint eventMin, uint eventMax)
    {
        var h = SetWinEventHook(eventMin, eventMax, 0, _hookDelegate!, 0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        if (h != 0) _hooks.Add(h);
    }

    private void OnWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (hwnd == 0 || idObject != 0 || idChild != 0) return;

        if (eventType == EVENT_OBJECT_SHOW)
        {
            string cls = GetClassName(hwnd);
            if (string.Equals(cls, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase)
                || string.Equals(cls, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid != _selfProcessId)
                {
                    TaskbarShownDetected?.Invoke();
                }
            }
            return;
        }

        if (eventType == EVENT_SYSTEM_MINIMIZESTART)
        {
            WindowMinimizing?.Invoke(hwnd);
            WindowsChanged?.Invoke();
            return;
        }

        if (eventType is EVENT_SYSTEM_FOREGROUND or EVENT_SYSTEM_MOVESIZEEND or EVENT_SYSTEM_MINIMIZEEND)
        {
            var fg = GetForegroundWindowInfo();
            ForegroundChanged?.Invoke(fg);
            WindowsChanged?.Invoke();
            return;
        }

        // Filter out child controls, tooltips, and invisible helper HWNDs so EVENT_OBJECT_CREATE/HIDE/NAMECHANGE
        // never spam Dock refreshes dozens of times per second!
        if (GetAncestor(hwnd, 2 /* GA_ROOT */) != hwnd) return;
        int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0 || (exStyle & WS_EX_NOACTIVATE) != 0) return;

        WindowsChanged?.Invoke();
    }

    private bool TryBuildWindowInfo(nint hwnd, out WindowInfo? info)
    {
        info = null;
        if (!IsWindowVisible(hwnd)) return false;

        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == _selfProcessId) return false;

        int exStyle = GetWindowLongW(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0 || (exStyle & WS_EX_NOACTIVATE) != 0) return false;

        bool hasOwner = GetWindow(hwnd, GW_OWNER) != 0;
        if (hasOwner && (exStyle & WS_EX_APPWINDOW) == 0) return false;

        if (IsCloaked(hwnd)) return false;

        string title = GetWindowTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title)) return false;

        string className = GetClassName(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow")
        {
            return false;
        }

        var (effectivePid, exePath, shellDisplayName) = ResolveEffectiveAppIdentity(hwnd, pid, className);
        if (string.IsNullOrWhiteSpace(exePath)) return false;

        // Skip orphaned/empty ApplicationFrameHost shells that have no hosted UWP CoreWindow process
        if (exePath.EndsWith(@"\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase) && effectivePid == pid)
        {
            return false;
        }

        string appName = !string.IsNullOrWhiteSpace(shellDisplayName)
            ? shellDisplayName
            : ResolveDisplayNameForPath(exePath);
        if (string.Equals(appName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            appName = title;
        }

        GetWindowRect(hwnd, out RECT rc);
        var bounds = new ScreenRect(rc.Left, rc.Top, rc.Right, rc.Bottom);
        info = new WindowInfo(
            hwnd,
            effectivePid,
            exePath,
            appName,
            title,
            className,
            IsIconic(hwnd),
            IsFlashing: _flashingPids.ContainsKey(pid) || _flashingPids.ContainsKey(effectivePid) || _flashingExes.ContainsKey(exePath),
            IsMaximized: IsZoomed(hwnd),
            Bounds: bounds);
        return true;
    }

    public static string ResolveDisplayNameForPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (DisplayNameCache.Count > 512)
        {
            DisplayNameCache.Clear();
        }

        return DisplayNameCache.GetOrAdd(path, static p =>
        {
            if (p.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            {
                string? shellName = TryQueryShellDisplayName(p);
                if (!string.IsNullOrWhiteSpace(shellName)) return shellName;
                int excl = p.LastIndexOf('!');
                int slash = p.LastIndexOf('\\');
                if (slash >= 0 && slash + 1 < p.Length)
                {
                    return excl > slash ? p[(slash + 1)..excl] : p[(slash + 1)..];
                }
                return p;
            }

            try
            {
                var vi = FileVersionInfo.GetVersionInfo(p);
                if (!string.IsNullOrWhiteSpace(vi.FileDescription)) return vi.FileDescription.Trim();
                if (!string.IsNullOrWhiteSpace(vi.ProductName)) return vi.ProductName.Trim();
            }
            catch { }

            return Path.GetFileNameWithoutExtension(p);
        });
    }

    /// <summary>
    /// Unwraps UWP ApplicationFrameHost wrapper windows to their real hosted CoreWindow child process
    /// and resolves packaged UWP/MSIX apps to shell:AppsFolder\{AUMID} so they get their genuine
    /// high-res Windows 11 PNG icon, localized app name, and clean Launchpad/Dock matching.
    /// </summary>
    private static (string ExePath, string? Aumid) QueryCachedProcessIdentity(uint pid)
    {
        if (pid == 0) return (string.Empty, null);
        long now = Environment.TickCount64;
        if (ProcessIdentityCache.TryGetValue(pid, out var cached) && (now - cached.CachedAtMs) < 120_000)
        {
            return (cached.ExePath, cached.Aumid);
        }

        if (ProcessIdentityCache.Count > 512)
        {
            ProcessIdentityCache.Clear();
        }

        string exePath = string.Empty;
        string? aumid = null;
        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc != 0)
        {
            try
            {
                var sb = new StringBuilder(1024);
                int size = sb.Capacity;
                if (QueryFullProcessImageNameW(hProc, 0, sb, ref size))
                {
                    exePath = sb.ToString();
                }

                uint aumidLen = 260;
                var aumidSb = new StringBuilder((int)aumidLen);
                if (GetApplicationUserModelId(hProc, ref aumidLen, aumidSb) == 0 && aumidSb.Length > 0)
                {
                    aumid = aumidSb.ToString();
                }
            }
            catch { }
            finally
            {
                CloseHandle(hProc);
            }
        }

        ProcessIdentityCache[pid] = (exePath, aumid, now);
        return (exePath, aumid);
    }

    private static (uint EffectivePid, string EffectivePath, string? ShellDisplayName) ResolveEffectiveAppIdentity(
        nint hwnd,
        uint hostPid,
        string className)
    {
        uint effectivePid = hostPid;
        var (exePath, aumid) = QueryCachedProcessIdentity(hostPid);

        bool isAppFrameHost = string.Equals(className, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase)
            || exePath.EndsWith(@"\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

        if (isAppFrameHost && hwnd != 0)
        {
            uint hostedChildPid = FindHostedUwpChildPid(hwnd, hostPid);
            if (hostedChildPid != 0 && hostedChildPid != hostPid)
            {
                effectivePid = hostedChildPid;
                var (childExe, childAumid) = QueryCachedProcessIdentity(hostedChildPid);
                if (!string.IsNullOrWhiteSpace(childExe))
                {
                    exePath = childExe;
                }
                aumid = childAumid;
            }
        }

        // Packaged UWP / MSIX / Microsoft Store apps (Settings, Calculator, Photos, Notepad, Paint, Terminal, etc.)
        // expose an AppUserModelId whose shell:AppsFolder\<AUMID> target yields their crisp native PNG icon!
        if (!string.IsNullOrWhiteSpace(aumid))
        {
            string shellPath = $"shell:AppsFolder\\{aumid}";
            string shellName = ResolveDisplayNameForPath(shellPath);
            return (effectivePid, shellPath, shellName);
        }

        return (effectivePid, exePath, null);
    }

    private static uint FindHostedUwpChildPid(nint frameHwnd, uint hostPid)
    {
        uint foundPid = 0;
        EnumChildWindows(frameHwnd, (child, _) =>
        {
            GetWindowThreadProcessId(child, out uint childPid);
            if (childPid != 0 && childPid != hostPid)
            {
                foundPid = childPid;
                return false;
            }
            return true;
        }, 0);
        return foundPid;
    }

    private static string QueryProcessPath(uint pid) => QueryCachedProcessIdentity(pid).ExePath;

    private static string? TryQueryShellDisplayName(string shellParsingName)
    {
        try
        {
            Guid iid = typeof(IShellItemDisplay).GUID;
            if (SHCreateItemFromParsingName(shellParsingName, 0, ref iid, out IShellItemDisplay? item) != 0 || item is null)
            {
                return null;
            }
            try
            {
                if (item.GetDisplayName(0 /* SIGDN_NORMALDISPLAY */, out nint pszName) == 0 && pszName != 0)
                {
                    try
                    {
                        return Marshal.PtrToStringUni(pszName)?.Trim();
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(pszName);
                    }
                }
            }
            finally
            {
                Marshal.ReleaseComObject(item);
            }
        }
        catch { }
        return null;
    }

    private static bool IsCloaked(nint hwnd)
    {
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    private static string GetWindowTitle(nint hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string GetClassName(nint hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);
    private delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    private interface IShellItemDisplay
    {
        int BindToHandler(nint pbc, ref Guid bhid, ref Guid riid, out nint ppv);
        int GetParent(out nint ppsi);
        [PreserveSig]
        int GetDisplayName(uint sigdnName, out nint ppszName);
        int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        int Compare(nint psi, uint hint, out int piOrder);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, ref Guid riid, out IShellItemDisplay? ppv);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetApplicationUserModelId(nint hProcess, ref uint applicationUserModelIdLength, StringBuilder applicationUserModelId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hwnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint hWnd, uint Msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hwnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
