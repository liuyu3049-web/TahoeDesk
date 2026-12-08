using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TahoeDesk.Core.Discovery;

/// <summary>
/// Imports all apps pinned to the native Windows 10/11 Taskbar (both Win32 .lnk shortcuts
/// in User Pinned\TaskBar + ImplicitAppShortcuts and UWP/MSIX Store apps referenced in
/// Explorer\Taskband\Favorites at both even and odd UTF-16LE PIDL byte offsets) in exact taskbar order,
/// skipping File Explorer (which TahoeDesk already pins leftmost).
/// </summary>
public static partial class TaskbarPinnedAppsImporter
{
    private const string TaskbandKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Taskband";

    [GeneratedRegex(@"[A-Za-z0-9][A-Za-z0-9._-]{2,}_[a-z0-9]{13}![A-Za-z0-9._-]+")]
    private static partial Regex UwpAumidRegex();

    public static IReadOnlyList<string> ImportFromWindowsTaskbar()
    {
        string taskBarDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar");

        var lnkByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(taskBarDir))
        {
            try
            {
                foreach (string lnk in Directory.EnumerateFiles(taskBarDir, "*.lnk", SearchOption.AllDirectories))
                {
                    lnkByName.TryAdd(Path.GetFileName(lnk), lnk);
                }
            }
            catch { }
        }

        var orderedTargets = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddTarget(string? rawTarget)
        {
            if (string.IsNullOrWhiteSpace(rawTarget)) return;
            string norm = rawTarget.Trim().TrimEnd('\\');
            if (IsExcludedTaskbarEntry(norm)) return;
            if (seen.Add(norm))
            {
                orderedTargets.Add(norm);
            }
        }

        // 1. Parse Explorer\Taskband\Favorites at BOTH even (0) and odd (1) UTF-16LE byte alignments!
        //    Windows PIDLs are not 2-byte aligned, so half of pinned .lnk names and UWP AUMIDs start on odd offsets.
        byte[]? favBytes = ReadTaskbandFavoritesBytes();
        if (favBytes is { Length: > 8 })
        {
            var tokens = ExtractOrderedFavoriteTokens(favBytes, lnkByName.Keys);
            foreach (var (isAumid, value) in tokens)
            {
                if (isAumid)
                {
                    string shellTarget = $"shell:AppsFolder\\{value}";
                    if (!string.IsNullOrWhiteSpace(WindowTracker.ResolveDisplayNameForPath(shellTarget)))
                    {
                        TryAddTarget(shellTarget);
                    }
                }
                else if (lnkByName.TryGetValue(value, out string? lnkPath))
                {
                    TryAddTarget(ResolveTaskbarShortcut(lnkPath));
                }
            }
        }

        // 2. Append any remaining .lnk files in User Pinned\TaskBar (including ImplicitAppShortcuts)
        foreach (var kv in lnkByName.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            TryAddTarget(ResolveTaskbarShortcut(kv.Value));
        }

        return orderedTargets;
    }

    /// <summary>
    /// Extracts ordered (.lnk filename or UWP AUMID) tokens from a Windows Taskband\Favorites binary blob,
    /// scanning both even (0) and odd (1) UTF-16LE alignments so unaligned PIDL entries are never missed.
    /// </summary>
    public static IReadOnlyList<(bool IsAumid, string Value)> ExtractOrderedFavoriteTokens(
        byte[] favoritesBlob,
        IEnumerable<string>? knownLnkFileNames = null)
    {
        if (favoritesBlob is null || favoritesBlob.Length < 8) return [];

        int evenLen = favoritesBlob.Length - (favoritesBlob.Length % 2);
        string evenText = Encoding.Unicode.GetString(favoritesBlob, 0, evenLen);

        int oddLen = (favoritesBlob.Length - 1) - ((favoritesBlob.Length - 1) % 2);
        string oddText = oddLen >= 2 ? Encoding.Unicode.GetString(favoritesBlob, 1, oddLen) : string.Empty;

        var matches = new List<(int ByteOffset, bool IsAumid, string Value)>();

        void ScanAlignment(string text, int byteOffsetBase)
        {
            if (string.IsNullOrEmpty(text)) return;

            foreach (Match m in UwpAumidRegex().Matches(text))
            {
                string val = m.Value.Trim();
                if (val.Length >= 18)
                {
                    matches.Add((m.Index * 2 + byteOffsetBase, true, val));
                }
            }

            if (knownLnkFileNames is not null)
            {
                foreach (string lnkName in knownLnkFileNames)
                {
                    if (string.IsNullOrWhiteSpace(lnkName)) continue;
                    int idx = text.IndexOf(lnkName, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        matches.Add((idx * 2 + byteOffsetBase, false, lnkName));
                    }
                }
            }
        }

        ScanAlignment(evenText, 0);
        ScanAlignment(oddText, 1);

        matches.Sort((a, b) => a.ByteOffset.CompareTo(b.ByteOffset));

        var result = new List<(bool IsAumid, string Value)>(matches.Count);
        var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in matches)
        {
            string key = $"{(m.IsAumid ? "A" : "L")}:{m.Value}";
            if (dedup.Add(key))
            {
                result.Add((m.IsAumid, m.Value));
            }
        }
        return result;
    }

    public static IReadOnlyList<string> MergePinnedApps(IReadOnlyList<string> existing, IReadOnlyList<string> imported, out int addedCount)
    {
        var merged = new List<string>(existing.Count + imported.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string p in existing)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string norm = p.Trim().TrimEnd('\\');
            if (seen.Add(norm)) merged.Add(norm);
        }

        addedCount = 0;
        foreach (string p in imported)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            string norm = p.Trim().TrimEnd('\\');
            if (IsExcludedTaskbarEntry(norm)) continue;
            if (seen.Add(norm))
            {
                merged.Add(norm);
                addedCount++;
            }
        }

        return merged;
    }

    public static bool IsExcludedTaskbarEntry(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return true;
        if (path.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(@"\File Explorer.lnk", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.EndsWith(@"\TahoeDesk.exe", StringComparison.OrdinalIgnoreCase)) return true;
        if (path.Contains("Microsoft.Windows.Explorer", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string? ResolveTaskbarShortcut(string lnkPath)
    {
        if (IsExcludedTaskbarEntry(lnkPath)) return null;
        string resolved = InstalledAppScanner.ResolveShortcutTargetOrSelf(lnkPath);
        if (IsExcludedTaskbarEntry(resolved)) return null;
        if (File.Exists(resolved) || resolved.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            return resolved;
        }
        return File.Exists(lnkPath) ? lnkPath : null;
    }

    private static byte[]? ReadTaskbandFavoritesBytes()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TaskbandKeyPath, writable: false);
            return key?.GetValue("Favorites") as byte[];
        }
        catch
        {
            return null;
        }
    }
}
