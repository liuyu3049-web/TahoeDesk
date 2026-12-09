using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using TahoeDesk.Core.MenuEngine;

namespace TahoeDesk.Core.Notifications;

public sealed record WindowsToastPayload(string AppName, string Body, string PrimaryId = "");

/// <summary>
/// Zero-injection, standard-user Windows 11 Toast notification mirror.
/// Watches Windows Push Notification Service's local SQLite WAL file
/// (%LOCALAPPDATA%\Microsoft\Windows\Notifications\wpndatabase.db-wal) via FileSystemWatcher
/// and performs brief, read-only queries via the OS-builtin winsqlite3.dll (SQLITE_OPEN_READONLY).
/// Captures every Windows 11 Toast notification in real time (Antigravity task completion &amp;
/// permission approval prompts, Codex task completion, Gemini, WeChat, Edge, etc.) with ~0 KB
/// persistent cache and zero UI Automation / DLL injection fragility.
/// </summary>
public sealed class WindowsToastWatcher : IDisposable
{
    private const int SQLITE_OPEN_READONLY = 0x00000001;
    private const int SQLITE_OK = 0;
    private const int SQLITE_ROW = 100;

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

    private static readonly Regex TextTagFallbackRegex = new(
        @"<text\b[^>]*>(.*?)</text>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private readonly object _gate = new();
    private readonly string _notificationsDir;
    private readonly string _dbPath;
    private readonly string _walPath;
    private FileSystemWatcher? _watcher;
    private Timer? _debounceTimer;
    private Timer? _fallbackTimer;
    private long _lastSeenId;
    private long _startupFileTime;
    private long _lastWalLength = -1;
    private long _lastWalWriteTicks = -1;
    private string _lastSignature = string.Empty;
    private long _lastSignatureTicks;
    private bool _disposed;

    public event Action<WindowsToastPayload>? ToastReceived;

    public WindowsToastWatcher()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Microsoft",
            "Windows",
            "Notifications"))
    {
    }

    internal WindowsToastWatcher(string notificationsDir)
    {
        _notificationsDir = notificationsDir;
        _dbPath = Path.Combine(notificationsDir, "wpndatabase.db");
        _walPath = Path.Combine(notificationsDir, "wpndatabase.db-wal");
    }

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _watcher is not null) return;
            if (!Directory.Exists(_notificationsDir) || !File.Exists(_dbPath)) return;

            _startupFileTime = DateTime.UtcNow.ToFileTimeUtc();
            SeedHighWaterMark();
            RecordWalStamp();

            _debounceTimer = new Timer(_ => PollNewToasts(), null, Timeout.Infinite, Timeout.Infinite);
            // Low-overhead 10s stat-only backup check in case a WAL checkpoint misses an FSW event
            bool fswStarted = false;
            try
            {
                var fsw = new FileSystemWatcher(_notificationsDir, "wpndatabase.db*")
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                    IncludeSubdirectories = false,
                    EnableRaisingEvents = true
                };
                fsw.Changed += OnDbFileChanged;
                fsw.Created += OnDbFileChanged;
                fsw.Renamed += OnDbFileChanged;
                _watcher = fsw;
                fswStarted = true;
            }
            catch
            {
                // Fallback timer still runs if FileSystemWatcher cannot initialize
            }
            int backupPeriodMs = fswStarted ? 10_000 : 2500;
            _fallbackTimer = new Timer(_ => CheckWalStampAndPoll(), null, backupPeriodMs, backupPeriodMs);
        }
    }

    private void OnDbFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed) return;
        try
        {
            _debounceTimer?.Change(60, Timeout.Infinite);
        }
        catch { }
    }

    private void CheckWalStampAndPoll()
    {
        if (_disposed) return;
        try
        {
            long len = 0;
            long ticks = 0;
            if (File.Exists(_walPath))
            {
                var fi = new FileInfo(_walPath);
                len = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            else if (File.Exists(_dbPath))
            {
                var fi = new FileInfo(_dbPath);
                len = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }

            bool changed;
            lock (_gate)
            {
                if (_disposed) return;
                changed = len != _lastWalLength || ticks != _lastWalWriteTicks;
                if (changed)
                {
                    _lastWalLength = len;
                    _lastWalWriteTicks = ticks;
                }
            }
            if (!changed) return;
            PollNewToasts();
        }
        catch { }
    }

    private void RecordWalStamp()
    {
        try
        {
            string target = File.Exists(_walPath) ? _walPath : _dbPath;
            if (File.Exists(target))
            {
                var fi = new FileInfo(target);
                _lastWalLength = fi.Length;
                _lastWalWriteTicks = fi.LastWriteTimeUtc.Ticks;
            }
        }
        catch { }
    }

    private void SeedHighWaterMark()
    {
        nint db = 0;
        try
        {
            if (sqlite3_open_v2(_dbPath, out db, SQLITE_OPEN_READONLY, 0) != SQLITE_OK || db == 0) return;
            sqlite3_busy_timeout(db, 200);

            const string sql = "SELECT COALESCE(MAX(Id), 0), COALESCE(MAX(ArrivalTime), 0) FROM Notification WHERE Type = 'toast'";
            if (sqlite3_prepare_v2(db, sql, -1, out nint stmt, 0) == SQLITE_OK && stmt != 0)
            {
                try
                {
                    if (sqlite3_step(stmt) == SQLITE_ROW)
                    {
                        _lastSeenId = sqlite3_column_int64(stmt, 0);
                        long maxArrival = sqlite3_column_int64(stmt, 1);
                        if (maxArrival > _startupFileTime)
                        {
                            _startupFileTime = maxArrival;
                        }
                    }
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
        }
        catch { }
        finally
        {
            if (db != 0) sqlite3_close(db);
        }
    }

    private void PollNewToasts()
    {
        List<WindowsToastPayload>? payloads = null;

        lock (_gate)
        {
            if (_disposed) return;
            RecordWalStamp();

            nint db = 0;
            try
            {
                if (sqlite3_open_v2(_dbPath, out db, SQLITE_OPEN_READONLY, 0) != SQLITE_OK || db == 0) return;
                sqlite3_busy_timeout(db, 60);

                const string sql =
                    "SELECT n.Id, n.ArrivalTime, COALESCE(h.PrimaryId, ''), n.Payload " +
                    "FROM Notification n " +
                    "LEFT JOIN NotificationHandler h ON n.HandlerId = h.RecordId " +
                    "WHERE n.Type = 'toast' AND n.Id > ?1 AND n.ArrivalTime >= ?2 " +
                    "ORDER BY n.Id ASC LIMIT 16";

                if (sqlite3_prepare_v2(db, sql, -1, out nint stmt, 0) != SQLITE_OK || stmt == 0) return;
                try
                {
                    sqlite3_bind_int64(stmt, 1, _lastSeenId);
                    sqlite3_bind_int64(stmt, 2, _startupFileTime);

                    while (sqlite3_step(stmt) == SQLITE_ROW)
                    {
                        long id = sqlite3_column_int64(stmt, 0);
                        if (id > _lastSeenId) _lastSeenId = id;

                        string primaryId = ReadUtf8(sqlite3_column_text(stmt, 2), sqlite3_column_bytes(stmt, 2));
                        string xml = ReadUtf8(sqlite3_column_blob(stmt, 3), sqlite3_column_bytes(stmt, 3));

                        var parsed = ParseToastXml(primaryId, xml);
                        if (parsed is null) continue;

                        string sig = $"{parsed.AppName}|{parsed.Body}";
                        long now = Environment.TickCount64;
                        if (string.Equals(_lastSignature, sig, StringComparison.OrdinalIgnoreCase)
                            && (now - _lastSignatureTicks) < 3000)
                        {
                            continue;
                        }
                        _lastSignature = sig;
                        _lastSignatureTicks = now;

                        payloads ??= new List<WindowsToastPayload>(2);
                        payloads.Add(parsed);
                    }
                }
                finally
                {
                    sqlite3_finalize(stmt);
                }
            }
            catch { }
            finally
            {
                if (db != 0) sqlite3_close(db);
            }
        }

        if (payloads is null) return;
        foreach (var p in payloads)
        {
            try
            {
                ToastReceived?.Invoke(p);
            }
            catch { }
        }
    }

    /// <summary>
    /// Reads existing unread Windows 11 toast notifications from wpndatabase.db (read-only)
    /// to pre-populate the Notification Center drawer on startup.
    /// </summary>
    public IReadOnlyList<(WindowsToastPayload Payload, DateTimeOffset ArrivalTime)> ReadRecentNotifications(int limit = 15)
    {
        var results = new List<(WindowsToastPayload, DateTimeOffset)>();
        if (!File.Exists(_dbPath)) return results;

        nint db = 0;
        try
        {
            if (sqlite3_open_v2(_dbPath, out db, SQLITE_OPEN_READONLY, 0) != SQLITE_OK || db == 0) return results;
            sqlite3_busy_timeout(db, 200);

            const string sql =
                "SELECT n.ArrivalTime, COALESCE(h.PrimaryId, ''), n.Payload " +
                "FROM Notification n " +
                "LEFT JOIN NotificationHandler h ON n.HandlerId = h.RecordId " +
                "WHERE n.Type = 'toast' " +
                "ORDER BY n.ArrivalTime DESC LIMIT ?1";

            if (sqlite3_prepare_v2(db, sql, -1, out nint stmt, 0) != SQLITE_OK || stmt == 0) return results;
            try
            {
                sqlite3_bind_int64(stmt, 1, Math.Clamp(limit, 1, 50));
                while (sqlite3_step(stmt) == SQLITE_ROW)
                {
                    long ft = sqlite3_column_int64(stmt, 0);
                    string primaryId = ReadUtf8(sqlite3_column_text(stmt, 1), sqlite3_column_bytes(stmt, 1));
                    string xml = ReadUtf8(sqlite3_column_blob(stmt, 2), sqlite3_column_bytes(stmt, 2));
                    var parsed = ParseToastXml(primaryId, xml);
                    if (parsed is null) continue;

                    DateTimeOffset ts;
                    try { ts = ft > 0 ? DateTimeOffset.FromFileTime(ft) : DateTimeOffset.Now; }
                    catch { ts = DateTimeOffset.Now; }
                    results.Add((parsed, ts));
                }
            }
            finally
            {
                sqlite3_finalize(stmt);
            }
        }
        catch { }
        finally
        {
            if (db != 0) sqlite3_close(db);
        }

        return results;
    }

    public static WindowsToastPayload? ParseToastXml(string? primaryId, string? xmlPayload)
    {
        var texts = ExtractXmlTextNodes(xmlPayload);
        string resolvedApp = ResolveFriendlyAppNameFromPrimaryId(primaryId);

        var cleaned = CleanLines(texts);
        if (cleaned.Count == 0 && string.IsNullOrWhiteSpace(resolvedApp))
        {
            return null;
        }

        string appName;
        int bodyStartIndex;
        if (!string.IsNullOrWhiteSpace(resolvedApp))
        {
            appName = resolvedApp;
            // Avoid repeating the app name when the toast's first <text> already equals it (e.g. Antigravity)
            bodyStartIndex = cleaned.Count > 0 && string.Equals(cleaned[0], appName, StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;
        }
        else
        {
            appName = cleaned[0];
            bodyStartIndex = 1;
        }

        if (appName.Length > 36) appName = appName[..35] + "…";

        int remaining = cleaned.Count - bodyStartIndex;
        string body = remaining switch
        {
            <= 0 => "收到新通知 · 点击查看",
            1 => cleaned[bodyStartIndex],
            _ => $"{cleaned[bodyStartIndex]} · {cleaned[bodyStartIndex + 1]}"
        };

        if (body.Length > 84) body = body[..83] + "…";
        return new WindowsToastPayload(appName, body, primaryId ?? string.Empty);
    }

    public static string ResolveFriendlyAppNameFromPrimaryId(string? primaryId)
    {
        if (string.IsNullOrWhiteSpace(primaryId)) return string.Empty;
        string raw = primaryId.Trim();

        // Explicit high-priority known apps (AI agents, IM, browsers, terminals)
        if (raw.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)) return "Antigravity";
        if (raw.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
        if (raw.Contains("com.google.gemini", StringComparison.OrdinalIgnoreCase)) return "Gemini";
        if (raw.Contains("Weixin", StringComparison.OrdinalIgnoreCase)
            || raw.Contains("WeChat", StringComparison.OrdinalIgnoreCase)) return "微信";
        if (raw.Contains("cscec", StringComparison.OrdinalIgnoreCase)) return "中建通";
        if (raw.Contains("MicrosoftEdge", StringComparison.OrdinalIgnoreCase)) return "Microsoft Edge";
        if (raw.Contains("WindowsTerminal", StringComparison.OrdinalIgnoreCase)) return "终端";
        if (raw.Contains("WindowsPowerShell", StringComparison.OrdinalIgnoreCase)
            || raw.EndsWith("powershell.exe", StringComparison.OrdinalIgnoreCase)) return "Windows PowerShell";

        // Desktop AppUserModelID path (e.g. {1AC14E77-...}\Folder\app.exe or C:\...\app.exe)
        if (raw.Contains('\\'))
        {
            string fileName = Path.GetFileNameWithoutExtension(raw);
            if (!string.IsNullOrWhiteSpace(fileName))
            {
                return FriendlyAppNameResolver.Resolve(fileName, string.Empty, string.Empty);
            }
        }

        // Electron desktop AUMID (e.g. electron.app.Antigravity / electron.app.Cursor)
        if (raw.StartsWith("electron.app.", StringComparison.OrdinalIgnoreCase))
        {
            return raw["electron.app.".Length..].Trim();
        }

        // UWP / MSIX AUMID (e.g. Publisher.ProductName_8wekyb3d8bbwe!App)
        string candidate = raw;
        int bang = candidate.IndexOf('!');
        if (bang > 0) candidate = candidate[..bang];
        int underscore = candidate.LastIndexOf('_');
        if (underscore > 0 && candidate.Length - underscore <= 16)
        {
            candidate = candidate[..underscore];
        }

        if (candidate.Contains('.'))
        {
            string[] parts = candidate.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
            {
                // Reverse-DNS like com.vendor.product.windows -> pick product
                string last = parts[^1];
                if (parts.Length >= 3 && (last.Equals("windows", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("desktop", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("app", StringComparison.OrdinalIgnoreCase)
                    || last.Equals("stable", StringComparison.OrdinalIgnoreCase)))
                {
                    candidate = parts[^2];
                }
                else
                {
                    candidate = last;
                }
            }
        }

        if (string.IsNullOrWhiteSpace(candidate)) return string.Empty;
        return FriendlyAppNameResolver.Resolve(candidate, string.Empty, string.Empty);
    }

    public static WindowsToastPayload? ParseToastLines(IReadOnlyList<string> rawLines)
    {
        if (rawLines is null || rawLines.Count == 0) return null;

        var cleaned = CleanLines(rawLines);
        if (cleaned.Count == 0) return null;

        string appName = cleaned[0];
        if (appName.Length > 36) appName = appName[..35] + "…";

        string body = cleaned.Count switch
        {
            1 => "收到新通知 · 点击查看",
            2 => cleaned[1],
            _ => $"{cleaned[1]} · {cleaned[2]}"
        };

        if (body.Length > 84) body = body[..83] + "…";
        return new WindowsToastPayload(appName, body);
    }

    private static List<string> ExtractXmlTextNodes(string? xmlPayload)
    {
        var list = new List<string>(4);
        if (string.IsNullOrWhiteSpace(xmlPayload)) return list;

        try
        {
            var doc = XDocument.Parse(xmlPayload);
            foreach (var el in doc.Descendants())
            {
                if (string.Equals(el.Name.LocalName, "text", StringComparison.OrdinalIgnoreCase))
                {
                    string val = el.Value;
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        list.Add(val);
                    }
                }
            }
            if (list.Count > 0) return list;
        }
        catch
        {
            // Fall through to lightweight regex extraction if payload has non-XML trailing bytes
        }

        foreach (Match m in TextTagFallbackRegex.Matches(xmlPayload))
        {
            string val = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
            if (!string.IsNullOrWhiteSpace(val))
            {
                list.Add(val);
            }
        }

        return list;
    }

    private static List<string> CleanLines(IReadOnlyList<string> rawLines)
    {
        var cleaned = new List<string>(rawLines.Count);
        foreach (string raw in rawLines)
        {
            string s = (raw ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            while (s.Contains("  ", StringComparison.Ordinal))
            {
                s = s.Replace("  ", " ", StringComparison.Ordinal);
            }
            if (string.IsNullOrWhiteSpace(s) || IgnoredToastLabels.Contains(s)) continue;
            if (cleaned.Count > 0 && string.Equals(cleaned[^1], s, StringComparison.OrdinalIgnoreCase)) continue;
            cleaned.Add(s);
        }
        return cleaned;
    }

    private static string ReadUtf8(nint ptr, int len)
    {
        if (ptr == 0 || len <= 0) return string.Empty;
        byte[] buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;

            try { _watcher?.Dispose(); } catch { }
            _watcher = null;

            try { _debounceTimer?.Dispose(); } catch { }
            _debounceTimer = null;

            try { _fallbackTimer?.Dispose(); } catch { }
            _fallbackTimer = null;
        }
    }

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out nint db,
        int flags,
        nint zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(nint db);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_busy_timeout(nint db, int ms);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(
        nint db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string sql,
        int nByte,
        out nint stmt,
        nint tail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_bind_int64(nint stmt, int index, long value);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(nint stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(nint stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long sqlite3_column_int64(nint stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint sqlite3_column_text(nint stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern nint sqlite3_column_blob(nint stmt, int col);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_column_bytes(nint stmt, int col);
}
