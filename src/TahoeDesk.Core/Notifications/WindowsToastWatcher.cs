using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TahoeDesk.Core.Notifications;

public sealed record WindowsToastPayload(string AppName, string Body);

/// <summary>
/// Zero-injection, standard-user Windows 11 Toast notification mirror.
/// Listens for ShellExperienceHost's Windows.UI.Core.CoreWindow ("新通知" / "New notification")
/// and silently extracts visible Text elements via read-only COM UI Automation so desktop & AI agent
/// notifications (e.g. Antigravity, Codex task completion & approval prompts) also appear cleanly in
/// TahoeDesk's top-right macOS Liquid Glass notification banner.
/// </summary>
public sealed class WindowsToastWatcher : IDisposable
{
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const uint EVENT_OBJECT_SHOW = 0x8002;
    private const int UIA_ControlTypePropertyId = 30003;
    private const int UIA_TextControlTypeId = 50020;
    private const int TreeScope_Descendants = 4;

    private static readonly HashSet<string> IgnoredToastLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "新通知",
        "New notification",
        "通知",
        "Notification",
        "关闭",
        "Close",
        "设置",
        "Settings",
        "通知设置",
        "Notification settings",
        "展开",
        "Expand",
        "折叠",
        "Collapse",
        "全部清除",
        "Clear all",
        "取消",
        "Cancel",
        "更多选项",
        "More options"
    };

    private readonly object _dedupGate = new();
    private WinEventDelegate? _hookDelegate;
    private nint _hook;
    private string _lastSignature = string.Empty;
    private long _lastSignatureTicks;
    private bool _disposed;

    public event Action<WindowsToastPayload>? ToastReceived;

    public void Start()
    {
        if (_disposed || _hook != 0) return;
        _hookDelegate = OnWinEvent;
        _hook = SetWinEventHook(
            EVENT_OBJECT_SHOW,
            EVENT_OBJECT_SHOW,
            0,
            _hookDelegate,
            0,
            0,
            WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
    }

    public static WindowsToastPayload? ParseToastLines(IReadOnlyList<string> rawLines)
    {
        if (rawLines is null || rawLines.Count == 0) return null;

        var cleaned = new List<string>(rawLines.Count);
        foreach (string raw in rawLines)
        {
            string s = (raw ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (s.Contains("  ", StringComparison.Ordinal))
            {
                s = s.Replace("  ", " ", StringComparison.Ordinal);
            }
            if (string.IsNullOrWhiteSpace(s) || IgnoredToastLabels.Contains(s)) continue;
            // Deduplicate consecutive identical lines (Windows 11 toasts often repeat app header + title)
            if (cleaned.Count > 0 && string.Equals(cleaned[^1], s, StringComparison.OrdinalIgnoreCase)) continue;
            cleaned.Add(s);
        }

        if (cleaned.Count == 0) return null;

        string appName = cleaned[0];
        if (appName.Length > 36) appName = appName[..35] + "…";

        string body = cleaned.Count switch
        {
            1 => "收到新通知 · 点击查看",
            2 => cleaned[1],
            _ => $"{cleaned[1]} · {cleaned[2]}"
        };

        if (body.Length > 72) body = body[..71] + "…";
        return new WindowsToastPayload(appName, body);
    }

    private void OnWinEvent(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || hwnd == 0 || idObject != 0 || idChild != 0) return;

        string cls = GetClassName(hwnd);
        if (!string.Equals(cls, "Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)) return;

        string title = GetWindowTitle(hwnd);
        if (!IsToastWindowTitle(title)) return;

        // Verify window belongs to ShellExperienceHost (avoids touching normal UWP app CoreWindows)
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return;
        string exe = QueryProcessName(pid);
        if (!exe.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase)
            && !exe.Equals("StartMenuExperienceHost", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        nint targetHwnd = hwnd;
        _ = Task.Run(async () =>
        {
            try
            {
                // Allow XAML toast visual tree ~90ms to finish layout & text binding
                await Task.Delay(90).ConfigureAwait(false);
                if (_disposed || !IsWindowVisible(targetHwnd)) return;

                var lines = ReadToastTextLines(targetHwnd);
                var payload = ParseToastLines(lines);
                if (payload is null) return;

                string sig = $"{payload.AppName}|{payload.Body}";
                long now = Environment.TickCount64;
                lock (_dedupGate)
                {
                    if (string.Equals(_lastSignature, sig, StringComparison.OrdinalIgnoreCase)
                        && (now - _lastSignatureTicks) < 4000)
                    {
                        return;
                    }
                    _lastSignature = sig;
                    _lastSignatureTicks = now;
                }

                ToastReceived?.Invoke(payload);
            }
            catch { }
        });
    }

    private static bool IsToastWindowTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return false;
        return title.Equals("新通知", StringComparison.OrdinalIgnoreCase)
            || title.Equals("New notification", StringComparison.OrdinalIgnoreCase)
            || title.Contains("新通知", StringComparison.OrdinalIgnoreCase)
            || title.Contains("New notification", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> ReadToastTextLines(nint hwnd)
    {
        var lines = new List<string>(6);
        IUIAutomation? uia = null;
        IUIAutomationElement? root = null;
        IUIAutomationCondition? cond = null;
        IUIAutomationElementArray? found = null;

        try
        {
            var uiaType = Type.GetTypeFromCLSID(new Guid("ff48dba4-60ef-4201-aa87-54103eef594e"));
            if (uiaType is null) return lines;
            uia = Activator.CreateInstance(uiaType) as IUIAutomation;
            if (uia is null) return lines;

            if (uia.ElementFromHandle(hwnd, out root) != 0 || root is null) return lines;
            if (uia.CreatePropertyCondition(UIA_ControlTypePropertyId, UIA_TextControlTypeId, out cond) != 0 || cond is null) return lines;
            if (root.FindAll(TreeScope_Descendants, cond, out found) != 0 || found is null) return lines;

            if (found.GetLength(out int count) != 0 || count <= 0) return lines;
            int limit = Math.Min(count, 10);
            for (int i = 0; i < limit; i++)
            {
                IUIAutomationElement? item = null;
                try
                {
                    if (found.GetElement(i, out item) == 0 && item is not null)
                    {
                        if (item.GetCurrentName(out string? name) == 0 && !string.IsNullOrWhiteSpace(name))
                        {
                            lines.Add(name);
                        }
                    }
                }
                finally
                {
                    ReleaseCom(item);
                }
            }
        }
        catch { }
        finally
        {
            ReleaseCom(found);
            ReleaseCom(cond);
            ReleaseCom(root);
            ReleaseCom(uia);
        }

        return lines;
    }

    private static void ReleaseCom(object? comObj)
    {
        if (comObj is not null && Marshal.IsComObject(comObj))
        {
            try { Marshal.ReleaseComObject(comObj); } catch { }
        }
    }

    private static string GetClassName(nint hwnd)
    {
        var sb = new StringBuilder(128);
        int len = GetClassNameW(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private static string GetWindowTitle(nint hwnd)
    {
        int len = GetWindowTextLengthW(hwnd);
        if (len <= 0 || len > 128) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static string QueryProcessName(uint pid)
    {
        nint hProc = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (hProc == 0) return string.Empty;
        try
        {
            var sb = new StringBuilder(520);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(hProc, 0, sb, ref size)
                ? Path.GetFileNameWithoutExtension(sb.ToString())
                : string.Empty;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hook != 0)
        {
            UnhookWinEvent(_hook);
            _hook = 0;
        }
        _hookDelegate = null;
    }

    private delegate void WinEventDelegate(nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation
    {
        void _VtblGap1_3();
        [PreserveSig] int ElementFromHandle(nint hwnd, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
        void _VtblGap2_17();
        [PreserveSig] int CreatePropertyCondition(int propertyId, [MarshalAs(UnmanagedType.Struct)] object value, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationCondition? newCondition);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void _VtblGap1_3();
        [PreserveSig] int FindFirst(int scope, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? found);
        [PreserveSig] int FindAll(int scope, [MarshalAs(UnmanagedType.Interface)] IUIAutomationCondition condition, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElementArray? found);
        void _VtblGap2_15();
        [PreserveSig] int GetCurrentName([MarshalAs(UnmanagedType.BStr)] out string? retVal);
    }

    [ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationCondition { }

    [ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElementArray
    {
        [PreserveSig] int GetLength(out int length);
        [PreserveSig] int GetElement(int index, [MarshalAs(UnmanagedType.Interface)] out IUIAutomationElement? element);
    }

    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hWinEventHook);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hwnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, int dwFlags, StringBuilder lpExeName, ref int lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
