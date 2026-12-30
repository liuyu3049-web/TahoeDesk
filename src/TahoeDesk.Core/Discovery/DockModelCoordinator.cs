using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using TahoeDesk.Core.Config;

namespace TahoeDesk.Core.Discovery;

public static partial class DockModelCoordinator
{
    private const int MaxRecentItems = 3;

    [GeneratedRegex(@"(?<!\d)(\d{1,2})\s*%")]
    private static partial Regex PercentTitleRegex();

    // Matches versioned install folders created by auto-updaters (e.g. WPS "12.1.0.30810",
    // Discord/Electron "app-1.0.9162", WeChat "[4.0.1.12]", Chrome/Edge "131.0.6778.86").
    [GeneratedRegex(@"^(\[?v?\d+\.\d+(?:\.\d+){1,3}\]?|app-\d+\.\d+(?:\.\d+)*)$", RegexOptions.IgnoreCase)]
    private static partial Regex VersionSegmentRegex();

    private static readonly HashSet<string> WpsSuiteExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "wps.exe",
        "wpsoffice.exe",
        "ksolaunch.exe"
    };

    public static int? ExtractProgressPercent(IEnumerable<WindowInfo>? windows)
    {
        if (windows is null) return null;
        foreach (var w in windows)
        {
            if (string.IsNullOrWhiteSpace(w.Title)) continue;
            var m = PercentTitleRegex().Match(w.Title);
            if (m.Success && int.TryParse(m.Groups[1].Value, out int pct) && pct is >= 1 and <= 99)
            {
                return pct;
            }
        }
        return null;
    }

    /// <summary>
    /// Computes a canonical app identity key so auto-updated version folders (e.g. WPS 12.1.0.30321 vs 12.1.0.30810,
    /// Electron app-1.0.x, WeChat [4.x.x.x]), DOS 8.3 short paths (WPSOFF~1), and WPS Office suite launcher/shell
    /// binaries (wps.exe / wpsoffice.exe / ksolaunch.exe) all unify cleanly onto the pinned Dock icon!
    /// </summary>
    public static string GetCanonicalAppKey(string path)
    {
        string norm = ResolveLongPathIfNeeded(NormalizePath(path));
        if (norm.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
        {
            return norm;
        }

        string fileName = Path.GetFileName(norm);
        if (WpsSuiteExecutables.Contains(fileName)
            && (norm.Contains(@"\WPS Office\", StringComparison.OrdinalIgnoreCase)
                || norm.Contains(@"\Kingsoft\", StringComparison.OrdinalIgnoreCase)
                || norm.Contains(@"\office6\", StringComparison.OrdinalIgnoreCase)))
        {
            return "family:wps-office";
        }

        string[] parts = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3)
        {
            bool changed = false;
            for (int i = 1; i < parts.Length - 1; i++)
            {
                if (VersionSegmentRegex().IsMatch(parts[i]))
                {
                    parts[i] = "<ver>";
                    changed = true;
                }
            }
            if (changed)
            {
                return string.Join('\\', parts);
            }
        }

        return norm;
    }

    private static string ResolveLongPathIfNeeded(string path)
    {
        if (!path.Contains('~')) return path;
        try
        {
            var sb = new StringBuilder(512);
            uint len = GetLongPathNameW(path, sb, (uint)sb.Capacity);
            if (len > 0 && len < sb.Capacity)
            {
                return sb.ToString();
            }
        }
        catch { }
        return path;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetLongPathNameW(string lpszShortPath, StringBuilder lpszLongPath, uint cchBuffer);

    public static IReadOnlyList<DockItemModel> BuildDockItems(
        GlassSettings settings,
        IReadOnlyList<WindowInfo> runningWindows,
        IReadOnlyList<string> recentAppPaths,
        RecycleBinStatus recycleBin,
        IReadOnlyList<string>? stableRunningOrder = null,
        IReadOnlySet<string>? trayResidentExePaths = null)
    {
        var items = new List<DockItemModel>();

        var traySet = trayResidentExePaths is { Count: > 0 }
            ? new HashSet<string>(trayResidentExePaths.Select(GetCanonicalAppKey), StringComparer.OrdinalIgnoreCase)
            : null;
        var trayRawByKey = trayResidentExePaths is { Count: > 0 }
            ? trayResidentExePaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .GroupBy(GetCanonicalAppKey, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => NormalizePath(g.First()), StringComparer.OrdinalIgnoreCase)
            : null;

        // Group running windows by canonical app key (handles versioned folders, 8.3 short paths, and WPS suite)
        var runningByKey = runningWindows
            .Where(w => !string.IsNullOrWhiteSpace(w.ExecutablePath))
            .GroupBy(w => GetCanonicalAppKey(w.ExecutablePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var explorerWindows = runningWindows
            .Where(w => string.Equals(w.ClassName, "CabinetWClass", StringComparison.OrdinalIgnoreCase))
            .Select(w => w.Hwnd)
            .ToList();

        // Section 1: Leftmost fixed macOS-equivalent anchors + pinned apps
        items.Add(new DockItemModel(
            Id: "system:explorer",
            Title: "此电脑",
            TargetPath: "shell:MyComputerFolder",
            Kind: DockItemKind.Explorer,
            Section: DockSection.PinnedApps,
            IsPinned: true,
            IsRunning: explorerWindows.Count > 0,
            OpenWindowHandles: explorerWindows,
            IsFlashing: false));

        items.Add(new DockItemModel(
            Id: "system:launchpad",
            Title: "启动台",
            TargetPath: null,
            Kind: DockItemKind.Launchpad,
            Section: DockSection.PinnedApps,
            IsPinned: true,
            IsRunning: false,
            OpenWindowHandles: [],
            IsFlashing: false));

        var pinnedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rawPath in settings.PinnedAppPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) continue;
            string canonicalKey = GetCanonicalAppKey(rawPath);
            if (!pinnedSet.Add(canonicalKey)) continue;

            runningByKey.TryGetValue(canonicalKey, out var openList);
            bool hasVisibleWindow = openList is { Count: > 0 };
            bool isTrayResident = traySet?.Contains(canonicalKey) == true;
            string title = hasVisibleWindow
                ? openList![0].AppDisplayName
                : ResolveFallbackAppName(rawPath);
            // Prefer the live running executable path if the pinned versioned path was superseded by an auto-update
            string effectiveTarget = hasVisibleWindow && !string.IsNullOrWhiteSpace(openList![0].ExecutablePath)
                ? openList[0].ExecutablePath
                : rawPath;

            items.Add(new DockItemModel(
                Id: $"app:{canonicalKey}",
                Title: title,
                TargetPath: effectiveTarget,
                Kind: DockItemKind.Application,
                Section: DockSection.PinnedApps,
                IsPinned: true,
                IsRunning: hasVisibleWindow || isTrayResident,
                OpenWindowHandles: openList?.Select(w => w.Hwnd).ToList() ?? [],
                IsFlashing: openList?.Any(w => w.IsFlashing) ?? false,
                ProgressPercent: ExtractProgressPercent(openList)));
        }

        // Section 2: Unpinned running apps in STABLE first-seen order (never jumps to slot #1 on click!) + optional recent apps (max 3)
        var shownMiddle = new HashSet<string>(pinnedSet, StringComparer.OrdinalIgnoreCase);

        IEnumerable<string> orderedRunningKeys = stableRunningOrder is { Count: > 0 }
            ? stableRunningOrder.Select(GetCanonicalAppKey).Concat(runningByKey.Keys)
            : runningByKey.Keys;

        foreach (var appKey in orderedRunningKeys)
        {
            if (appKey.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (runningByKey.TryGetValue(appKey, out var list))
            {
                if (!shownMiddle.Add(appKey)) continue;
                items.Add(new DockItemModel(
                    Id: $"app:{appKey}",
                    Title: list[0].AppDisplayName,
                    TargetPath: list[0].ExecutablePath,
                    Kind: DockItemKind.Application,
                    Section: DockSection.RunningOrRecent,
                    IsPinned: false,
                    IsRunning: true,
                    OpenWindowHandles: list.Select(w => w.Hwnd).ToList(),
                    IsFlashing: list.Any(w => w.IsFlashing),
                    ProgressPercent: ExtractProgressPercent(list)));
            }
            else if (traySet?.Contains(appKey) == true && shownMiddle.Add(appKey))
            {
                string trayPath = trayRawByKey is not null && trayRawByKey.TryGetValue(appKey, out var raw) ? raw : appKey;
                // App was open and closed to system tray (e.g. WeChat X button): keep it in the Dock as running!
                items.Add(new DockItemModel(
                    Id: $"app:{appKey}",
                    Title: Path.GetFileNameWithoutExtension(trayPath),
                    TargetPath: trayPath,
                    Kind: DockItemKind.Application,
                    Section: DockSection.RunningOrRecent,
                    IsPinned: false,
                    IsRunning: true,
                    OpenWindowHandles: [],
                    IsFlashing: false));
            }
        }

        if (settings.ShowRecentApps)
        {
            int addedRecents = 0;
            foreach (var recent in recentAppPaths)
            {
                if (addedRecents >= MaxRecentItems) break;
                if (string.IsNullOrWhiteSpace(recent)) continue;
                string norm = NormalizePath(recent);
                string canonicalKey = GetCanonicalAppKey(norm);
                if (norm.EndsWith(@"\explorer.exe", StringComparison.OrdinalIgnoreCase)) continue;
                if (!shownMiddle.Add(canonicalKey)) continue;

                items.Add(new DockItemModel(
                    Id: $"recent:{canonicalKey}",
                    Title: ResolveFallbackAppName(recent),
                    TargetPath: recent,
                    Kind: DockItemKind.Application,
                    Section: DockSection.RunningOrRecent,
                    IsPinned: false,
                    IsRunning: false,
                    OpenWindowHandles: [],
                    IsFlashing: false));
                addedRecents++;
            }
        }

        // Section 3: Pinned folders + Minimized window thumbnails + Recycle Bin rightmost
        foreach (var folder in settings.PinnedFolderPaths)
        {
            if (string.IsNullOrWhiteSpace(folder)) continue;
            string name = Path.GetFileName(folder.TrimEnd('\\', '/'));
            if (string.IsNullOrWhiteSpace(name)) name = folder;

            items.Add(new DockItemModel(
                Id: $"folder:{NormalizePath(folder)}",
                Title: name,
                TargetPath: folder,
                Kind: DockItemKind.Folder,
                Section: DockSection.FoldersAndTrash,
                IsPinned: true,
                IsRunning: false,
                OpenWindowHandles: [],
                IsFlashing: false));
        }

        if (settings.ShowMinimizedWindowsInDock)
        {
            const int maxMinimizedDockTiles = 4;
            int addedMinimized = 0;
            foreach (var win in runningWindows)
            {
                if (!win.IsMinimized || win.Hwnd == 0) continue;
                if (addedMinimized >= maxMinimizedDockTiles) break;

                string title = string.IsNullOrWhiteSpace(win.Title) ? win.AppDisplayName : win.Title;
                items.Add(new DockItemModel(
                    Id: $"min:{win.Hwnd}",
                    Title: title,
                    TargetPath: win.ExecutablePath,
                    Kind: DockItemKind.MinimizedWindow,
                    Section: DockSection.FoldersAndTrash,
                    IsPinned: false,
                    IsRunning: true,
                    OpenWindowHandles: [win.Hwnd],
                    IsFlashing: win.IsFlashing));
                addedMinimized++;
            }
        }

        items.Add(new DockItemModel(
            Id: "system:recyclebin",
            Title: "回收站",
            TargetPath: "shell:RecycleBinFolder",
            Kind: DockItemKind.RecycleBin,
            Section: DockSection.FoldersAndTrash,
            IsPinned: true,
            IsRunning: false,
            OpenWindowHandles: [],
            IsFlashing: false,
            IsRecycleBinEmpty: recycleBin.IsEmpty));

        return items;
    }

    public static bool AreEquivalent(IReadOnlyList<DockItemModel> left, IReadOnlyList<DockItemModel> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;

        for (int i = 0; i < left.Count; i++)
        {
            var a = left[i];
            var b = right[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(a.Title, b.Title, StringComparison.Ordinal)
                || a.Kind != b.Kind
                || a.Section != b.Section
                || a.IsPinned != b.IsPinned
                || a.IsRunning != b.IsRunning
                || a.IsFlashing != b.IsFlashing
                || a.IsRecycleBinEmpty != b.IsRecycleBinEmpty
                || a.OpenWindowHandles.Count != b.OpenWindowHandles.Count)
            {
                return false;
            }
        }

        return true;
    }

    private static string ResolveFallbackAppName(string path)
        => path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
            ? WindowTracker.ResolveDisplayNameForPath(path)
            : Path.GetFileNameWithoutExtension(path);

    private static string NormalizePath(string path) => path.Trim().TrimEnd('\\');
}
