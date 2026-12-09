using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace TahoeDesk.Core.Shell;

/// <summary>
/// Installs standard user-mode WH_KEYBOARD_LL + WH_MOUSE_LL hooks to intercept clean single-press Win key taps
/// for Launchpad while keeping all Win+* combinations (Win+E, Win+D, Win+L, Win+V, Win+Shift+S, etc.) intact.
/// </summary>
public sealed class LowLevelWinKeyHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_MBUTTONDOWN = 0x0207;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_XBUTTONDOWN = 0x020B;
    private const uint WM_NCHITTEST = 0x0084;
    private const int HTCAPTION = 2;
    private const uint GA_ROOT = 2;
    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int SM_CXDOUBLECLK = 36;
    private const int SM_CYDOUBLECLK = 37;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint WM_QUIT = 0x0012;
    private const uint LLKHF_INJECTED = 0x00000010;
    private const uint LLMHF_INJECTED = 0x00000001;
    private const uint INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const ushort VK_UNASSIGNED_SUPPRESS = 0xFF;
    private const int VK_SHIFT = 0x10;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_CAPITAL = 0x14;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_TAB = 0x09;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SPACE = 0x20;
    private const int VK_LEFT = 0x25;
    private const int VK_UP = 0x26;
    private const int VK_RIGHT = 0x27;
    private const int VK_DOWN = 0x28;
    private const int VK_Q = 0x51;
    private const int VK_H = 0x48;

    private static readonly object DismissGate = new();
    private static event Action<int, int>? GlobalMouseDownForDismiss;
    private static event Action? GlobalEscapeForDismiss;
    private static volatile int _dismissListenerCount;

    public static void RegisterDismissListener(Action<int, int> onMouseDown, Action onEscape)
    {
        lock (DismissGate)
        {
            GlobalMouseDownForDismiss += onMouseDown;
            GlobalEscapeForDismiss += onEscape;
            _dismissListenerCount++;
        }
    }

    public static void UnregisterDismissListener(Action<int, int> onMouseDown, Action onEscape)
    {
        lock (DismissGate)
        {
            GlobalMouseDownForDismiss -= onMouseDown;
            GlobalEscapeForDismiss -= onEscape;
            if (_dismissListenerCount > 0) _dismissListenerCount--;
        }
    }

    private readonly WinKeyStateMachine _stateMachine = new();
    private readonly ShakeDetector _shakeDetector = new();
    private readonly LowLevelProc _keyboardProc;
    private readonly LowLevelProc _mouseProc;
    private readonly uint _selfProcessId = (uint)Environment.ProcessId;

    private Thread? _hookThread;
    private uint _hookThreadId;
    private volatile ScreenRect[] _menuBarVolumeZones = [];
    private uint _cachedDoubleClickMs = 500;
    private int _cachedDoubleClickDx = 10;
    private int _cachedDoubleClickDy = 10;
    private long _cachedMetricsRefreshMs;
    private nint _keyboardHook;
    private nint _mouseHook;
    private long _lastLeftDownTick;
    private int _lastLeftDownX;
    private int _lastLeftDownY;
    private bool _swallowNextLeftUp;
    private int _swallowedDigitVk;
    private int _swallowedTileVk;
    private bool _isLeftButtonDown;
    private bool _altTabSessionActive;
    private volatile bool _disposed;

    public LowLevelWinKeyHook()
    {
        _keyboardProc = KeyboardHookCallback;
        _mouseProc = MouseHookCallback;
    }

    public event Action? SingleWinPressed;
    public event Action<int>? WinDigitPressed;
    public event Action<bool>? AltTabStepRequested;
    public event Action? AltTabCommitted;
    public event Action? AltTabCancelled;
    public event Action<char>? AltTabQuickAction;
    public event Action<nint>? TitleBarDoubleClicked;
    public event Action<nint, ScreenRect>? TitleBarClientDoubleClicked;
    public event Action<int>? MenuBarVolumeWheelStepped;
    public event Action<WindowTilePreset>? WindowTileRequested;
    public event Action<nint, bool>? QuickLookRequested;
    public event Action<int, int>? DragShakeDetected;
    public event Action? ImeSwitchKeyObserved;

    public Func<int, int, bool>? IsPointInMenuBarVolumeZone { get; set; }
    public void UpdateMenuBarVolumeZones(ScreenRect[] zones) => _menuBarVolumeZones = zones ?? [];
    public Func<bool>? IsQuickLookVisibleCheck { get; set; }
    public bool Enabled { get; set; } = true;
    public bool WinDigitShortcutsEnabled { get; set; } = true;
    public bool WindowTilingEnabled { get; set; } = true;
    public bool QuickLookEnabled { get; set; } = true;
    public bool FileShelfShakeEnabled { get; set; } = true;
    public bool MacAppSwitcherEnabled { get; set; }
    public bool IsFullscreenActive { get; set; }
    public bool TitleBarDoubleClickEnabled { get; set; } = true;

    public void Start()
    {
        if (_disposed || _hookThread is not null) return;

        using var readyEvent = new ManualResetEventSlim(false);
        _hookThread = new Thread(() => RunHookMessageLoop(readyEvent))
        {
            Name = "TahoeDesk.LowLevelInputHook",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _hookThread.Start();
        readyEvent.Wait(1500);
    }

    private void RunHookMessageLoop(ManualResetEventSlim readyEvent)
    {
        try
        {
            _hookThreadId = GetCurrentThreadId();
            RefreshDoubleClickMetrics(Environment.TickCount64);
            // Force message queue creation before SetWindowsHookExW
            PeekMessageW(out _, 0, 0, 0, 0);

            nint hMod = GetModuleHandleW(null);
            _keyboardHook = SetWindowsHookExW(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
            _mouseHook = SetWindowsHookExW(WH_MOUSE_LL, _mouseProc, hMod, 0);
        }
        finally
        {
            readyEvent.Set();
        }

        while (!_disposed && GetMessageW(out MSG msg, 0, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
        if (_mouseHook != 0)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
    }

    private void RefreshDoubleClickMetrics(long now)
    {
        if (now - _cachedMetricsRefreshMs < 30_000 && _cachedMetricsRefreshMs != 0) return;
        _cachedMetricsRefreshMs = now;
        _cachedDoubleClickMs = Math.Clamp(GetDoubleClickTime(), 200u, 800u);
        _cachedDoubleClickDx = Math.Max(10, GetSystemMetrics(SM_CXDOUBLECLK));
        _cachedDoubleClickDy = Math.Max(10, GetSystemMetrics(SM_CYDOUBLECLK));
    }

    private nint KeyboardHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != 0)
        {
            // Direct zero-allocation native struct field reads (avoids PtrToStructure boxing on every keystroke)
            int vk = Marshal.ReadInt32(lParam, 0);
            uint flags = unchecked((uint)Marshal.ReadInt32(lParam, 8));
            bool isInjected = (flags & LLKHF_INJECTED) != 0;
            int msg = (int)wParam;

            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                if (vk == VK_ESCAPE && _dismissListenerCount > 0)
                {
                    Action? escHandler;
                    lock (DismissGate) { escHandler = GlobalEscapeForDismiss; }
                    if (escHandler is not null)
                    {
                        ThreadPool.QueueUserWorkItem(_ => escHandler());
                    }
                }

                if (!isInjected && MacAppSwitcherEnabled && !IsFullscreenActive)
                {
                    bool altDown = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;
                    bool ctrlDown = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                    if (altDown && !ctrlDown && !_stateMachine.IsWinHeld && vk == VK_TAB)
                    {
                        bool shiftDown = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                        _altTabSessionActive = true;
                        ThreadPool.QueueUserWorkItem(_ => AltTabStepRequested?.Invoke(shiftDown));
                        return (nint)1;
                    }

                    if (_altTabSessionActive)
                    {
                        if (vk == VK_ESCAPE)
                        {
                            _altTabSessionActive = false;
                            ThreadPool.QueueUserWorkItem(_ => AltTabCancelled?.Invoke());
                            return (nint)1;
                        }
                        if (vk is VK_Q or VK_H)
                        {
                            char ch = vk == VK_Q ? 'Q' : 'H';
                            ThreadPool.QueueUserWorkItem(_ => AltTabQuickAction?.Invoke(ch));
                            return (nint)1;
                        }
                    }
                }

                // Win + Alt + Arrows / 1..3 for macOS Sequoia Window Tiling
                if (!isInjected && WindowTilingEnabled && !IsFullscreenActive
                    && _stateMachine.IsWinHeld
                    && (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
                    && (GetAsyncKeyState(VK_CONTROL) & 0x8000) == 0
                    && (GetAsyncKeyState(VK_SHIFT) & 0x8000) == 0)
                {
                    WindowTilePreset? preset = vk switch
                    {
                        VK_LEFT => WindowTilePreset.LeftHalf,
                        VK_RIGHT => WindowTilePreset.RightHalf,
                        VK_UP => WindowTilePreset.Maximize,
                        VK_DOWN => WindowTilePreset.Center,
                        0x31 => WindowTilePreset.LeftThird,
                        0x32 => WindowTilePreset.CenterThird,
                        0x33 => WindowTilePreset.RightThird,
                        _ => null
                    };
                    if (preset.HasValue)
                    {
                        _stateMachine.MarkChordOccurred();
                        _swallowedTileVk = vk;
                        InjectDummySuppressionKey();
                        var p = preset.Value;
                        ThreadPool.QueueUserWorkItem(_ => WindowTileRequested?.Invoke(p));
                        return (nint)1;
                    }
                }

                // Bare Spacebar in File Explorer / Desktop -> macOS QuickLook preview
                if (!isInjected && QuickLookEnabled && !IsFullscreenActive && vk == VK_SPACE
                    && !_stateMachine.IsWinHeld
                    && (GetAsyncKeyState(VK_CONTROL) & 0x8000) == 0
                    && (GetAsyncKeyState(VK_MENU) & 0x8000) == 0
                    && (GetAsyncKeyState(VK_SHIFT) & 0x8000) == 0)
                {
                    if (IsQuickLookVisibleCheck?.Invoke() == true)
                    {
                        ThreadPool.QueueUserWorkItem(_ => QuickLookRequested?.Invoke(0, false));
                        return (nint)1;
                    }
                    if (ExplorerSelectionService.IsExplorerOrDesktopForeground(out nint fgHwnd, out bool isDesktop))
                    {
                        ThreadPool.QueueUserWorkItem(_ => QuickLookRequested?.Invoke(fgHwnd, isDesktop));
                        return (nint)1;
                    }
                }

                if (!isInjected && WinDigitShortcutsEnabled && !IsFullscreenActive
                    && _stateMachine.IsWinHeld && vk is >= 0x31 and <= 0x39
                    && (GetAsyncKeyState(VK_SHIFT) & 0x8000) == 0
                    && (GetAsyncKeyState(VK_CONTROL) & 0x8000) == 0
                    && (GetAsyncKeyState(VK_MENU) & 0x8000) == 0)
                {
                    _stateMachine.MarkChordOccurred();
                    _swallowedDigitVk = vk;
                    InjectDummySuppressionKey();
                    int dockIndex = vk - 0x31;
                    ThreadPool.QueueUserWorkItem(_ => WinDigitPressed?.Invoke(dockIndex));
                    return (nint)1;
                }

                _stateMachine.OnKeyDown(vk, isInjected, Enabled, IsFullscreenActive);
            }
            else if (msg is WM_KEYUP or WM_SYSKEYUP)
            {
                if (!isInjected && _altTabSessionActive && vk is VK_MENU or VK_LMENU or VK_RMENU)
                {
                    _altTabSessionActive = false;
                    ThreadPool.QueueUserWorkItem(_ => AltTabCommitted?.Invoke());
                }
                else if (!isInjected && _altTabSessionActive && vk is VK_TAB or VK_Q or VK_H)
                {
                    return (nint)1;
                }

                if (!isInjected && _swallowedDigitVk != 0 && vk == _swallowedDigitVk)
                {
                    _swallowedDigitVk = 0;
                    return (nint)1;
                }

                if (!isInjected && _swallowedTileVk != 0 && vk == _swallowedTileVk)
                {
                    _swallowedTileVk = 0;
                    return (nint)1;
                }

                var action = _stateMachine.OnKeyUp(vk, isInjected, Enabled, IsFullscreenActive);
                if (action == WinKeyAction.SuppressStartAndTrigger)
                {
                    InjectDummySuppressionKey();
                    ThreadPool.QueueUserWorkItem(_ => SingleWinPressed?.Invoke());
                }

                if (!isInjected && vk is VK_SHIFT or VK_LSHIFT or VK_RSHIFT or VK_CAPITAL or VK_SPACE)
                {
                    var imeHandler = ImeSwitchKeyObserved;
                    if (imeHandler is not null)
                    {
                        ThreadPool.QueueUserWorkItem(_ => imeHandler());
                    }
                }
            }
        }

        return CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private nint MouseHookCallback(int nCode, nint wParam, nint lParam)
    {
        if (nCode >= 0 && lParam != 0)
        {
            int msg = (int)wParam;
            if (msg == WM_MOUSEMOVE)
            {
                // Ultra-fast path: when not dragging, skip ALL marshaling & shake math on 1000Hz mouse moves!
                if (_isLeftButtonDown && FileShelfShakeEnabled && !IsFullscreenActive)
                {
                    uint flags = unchecked((uint)Marshal.ReadInt32(lParam, 12));
                    if ((flags & LLMHF_INJECTED) == 0)
                    {
                        int ptX = Marshal.ReadInt32(lParam, 0);
                        if (_shakeDetector.OnMove(ptX, Environment.TickCount64))
                        {
                            int ptY = Marshal.ReadInt32(lParam, 4);
                            ThreadPool.QueueUserWorkItem(_ => DragShakeDetected?.Invoke(ptX, ptY));
                        }
                    }
                }
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (msg == WM_LBUTTONUP)
            {
                _isLeftButtonDown = false;
                _shakeDetector.OnDragEnd();
                if (_swallowNextLeftUp)
                {
                    _swallowNextLeftUp = false;
                    return (nint)1;
                }
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (msg == WM_MOUSEWHEEL && !IsFullscreenActive)
            {
                var zones = _menuBarVolumeZones;
                var checkZone = zones.Length == 0 ? IsPointInMenuBarVolumeZone : null;
                if (zones.Length > 0 || checkZone is not null)
                {
                    uint flags = unchecked((uint)Marshal.ReadInt32(lParam, 12));
                    if ((flags & LLMHF_INJECTED) == 0)
                    {
                        int ptX = Marshal.ReadInt32(lParam, 0);
                        int ptY = Marshal.ReadInt32(lParam, 4);
                        bool inZone = false;
                        for (int i = 0; i < zones.Length; i++)
                        {
                            var z = zones[i];
                            if (ptX >= z.Left && ptX <= z.Right && ptY >= z.Top && ptY <= z.Bottom)
                            {
                                inZone = true;
                                break;
                            }
                        }
                        if (!inZone && checkZone is not null)
                        {
                            inZone = checkZone(ptX, ptY);
                        }

                        if (inZone)
                        {
                            uint mouseData = unchecked((uint)Marshal.ReadInt32(lParam, 8));
                            short delta = unchecked((short)((mouseData >> 16) & 0xFFFF));
                            if (delta != 0)
                            {
                                int step = delta > 0 ? 4 : -4;
                                ThreadPool.QueueUserWorkItem(_ => MenuBarVolumeWheelStepped?.Invoke(step));
                                return (nint)1;
                            }
                        }
                    }
                }
                return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
            }

            if (msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN or WM_XBUTTONDOWN)
            {
                _stateMachine.OnMouseButtonDown();

                if (_dismissListenerCount > 0 && msg is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
                {
                    int dx = Marshal.ReadInt32(lParam, 0);
                    int dy = Marshal.ReadInt32(lParam, 4);
                    Action<int, int>? dismissHandler;
                    lock (DismissGate) { dismissHandler = GlobalMouseDownForDismiss; }
                    if (dismissHandler is not null)
                    {
                        ThreadPool.QueueUserWorkItem(_ => dismissHandler(dx, dy));
                    }
                }

                if (msg == WM_LBUTTONDOWN)
                {
                    uint flags = unchecked((uint)Marshal.ReadInt32(lParam, 12));
                    if ((flags & LLMHF_INJECTED) == 0)
                    {
                        _isLeftButtonDown = true;
                        if (!IsFullscreenActive)
                        {
                            var pt = new POINT { X = Marshal.ReadInt32(lParam, 0), Y = Marshal.ReadInt32(lParam, 4) };
                            if (FileShelfShakeEnabled)
                            {
                                _shakeDetector.OnDragStart(pt.X, Environment.TickCount64);
                            }
                            if (TitleBarDoubleClickEnabled && TryInterceptTitleBarDoubleClick(pt))
                            {
                                _swallowNextLeftUp = true;
                                return (nint)1;
                            }
                        }
                    }
                }
            }
        }

        return CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private bool TryInterceptTitleBarDoubleClick(POINT pt)
    {
        long now = Environment.TickCount64;
        RefreshDoubleClickMetrics(now);
        bool isDoubleClick = _lastLeftDownTick != 0
            && (now - _lastLeftDownTick) <= _cachedDoubleClickMs
            && Math.Abs(pt.X - _lastLeftDownX) <= _cachedDoubleClickDx
            && Math.Abs(pt.Y - _lastLeftDownY) <= _cachedDoubleClickDy;

        _lastLeftDownTick = now;
        _lastLeftDownX = pt.X;
        _lastLeftDownY = pt.Y;

        if (!isDoubleClick) return false;

        nint hitWnd = WindowFromPoint(pt);
        if (hitWnd == 0) return false;
        nint root = GetAncestor(hitWnd, GA_ROOT);
        if (root == 0 || !IsWindowVisible(root) || IsZoomed(root) || IsHungAppWindow(root)) return false;

        GetWindowThreadProcessId(root, out uint pid);
        if (pid == 0 || pid == _selfProcessId) return false;

        int exStyle = GetWindowLongW(root, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0) return false;

        int style = GetWindowLongW(root, GWL_STYLE);
        if ((style & (WS_THICKFRAME | WS_MAXIMIZEBOX)) == 0) return false;

        if (!GetWindowRect(root, out RECT rc)) return false;
        int winW = rc.Right - rc.Left;
        int winH = rc.Bottom - rc.Top;
        if (winW < 280 || winH < 180) return false;

        // Fast geometric gate: must be within the top titlebar band (~96px max on 200% DPI)
        // and clearly outside the top-right Min/Max/Close button cluster (DPI-safe up to 200%).
        int buttonZonePx = Math.Min(210, Math.Max(140, winW / 3));
        if (pt.Y < rc.Top || pt.Y > rc.Top + 96) return false;
        if (pt.X > rc.Right - buttonZonePx) return false;

        nint lp = (nint)((pt.Y << 16) | (pt.X & 0xFFFF));
        bool isCaptionHit = false;
        if (SendMessageTimeoutW(root, WM_NCHITTEST, 0, lp, SMTO_ABORTIFHUNG, 15, out nint hitResult) != 0)
        {
            isCaptionHit = (int)hitResult == HTCAPTION;
        }
        if (!isCaptionHit && hitWnd != root && IsWindowVisible(hitWnd)
            && SendMessageTimeoutW(hitWnd, WM_NCHITTEST, 0, lp, SMTO_ABORTIFHUNG, 12, out nint childHit) != 0)
        {
            isCaptionHit = (int)childHit == HTCAPTION;
        }

        // Reset double-click sequence so a fast triple-click does not double-trigger
        _lastLeftDownTick = 0;
        nint targetHwnd = root;

        if (isCaptionHit)
        {
            ThreadPool.QueueUserWorkItem(_ => TitleBarDoubleClicked?.Invoke(targetHwnd));
            return true;
        }

        // Layer 2 for custom-drawn client-area titlebars (e.g. WeChat 4.0 Qt6 Weixin.exe, WeCom/中建通 cscec.exe):
        // Do NOT swallow the click (so tabs/buttons/search bars still work normally); instead notify App
        // to watch for ~150ms whether the app maximizes itself in response to this titlebar double-click!
        var preRect = new ScreenRect(rc.Left, rc.Top, rc.Right, rc.Bottom);
        ThreadPool.QueueUserWorkItem(_ => TitleBarClientDoubleClicked?.Invoke(targetHwnd, preRect));
        return false;
    }

    private static void InjectDummySuppressionKey()
    {
        var inputs = new INPUT[2];
        inputs[0].type = INPUT_KEYBOARD;
        inputs[0].u.ki.wVk = VK_UNASSIGNED_SUPPRESS;
        inputs[0].u.ki.dwFlags = 0;

        inputs[1].type = INPUT_KEYBOARD;
        inputs[1].u.ki.wVk = VK_UNASSIGNED_SUPPRESS;
        inputs[1].u.ki.dwFlags = KEYEVENTF_KEYUP;

        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        uint tid = _hookThreadId;
        if (tid != 0)
        {
            PostThreadMessageW(tid, WM_QUIT, 0, 0);
        }

        var thread = _hookThread;
        _hookThread = null;
        if (thread is not null && thread.IsAlive && Thread.CurrentThread != thread)
        {
            thread.Join(500);
        }

        if (_keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
        }
        if (_mouseHook != 0)
        {
            UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }
        _stateMachine.Reset();
    }

    private delegate nint LowLevelProc(int nCode, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookExW(int idHook, LowLevelProc lpfn, nint hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hhk);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hhk, int nCode, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsZoomed(nint hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowLongW(nint hwnd, int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(
        nint hWnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
        public uint lPrivate;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, uint Msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(nint hwnd);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
