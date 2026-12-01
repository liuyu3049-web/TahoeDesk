using System;
using System.Collections.Generic;
using System.Linq;
using TahoeDesk.Core.Discovery;

namespace TahoeDesk.Core.Shell;

public sealed record StageAppGroup(
    string GroupKey,
    string AppName,
    string ExecutablePath,
    string PrimaryTitle,
    IReadOnlyList<nint> WindowHandles,
    bool IsFlashing);

/// <summary>
/// Pure testable macOS Stage Manager grouping coordinator.
/// Separates the currently active stage app from up to 5 recent background app groups
/// shown on the left side strip.
/// </summary>
public static class StageManagerCoordinator
{
    public static IReadOnlyList<StageAppGroup> BuildSideGroups(
        IReadOnlyList<WindowInfo> topLevelWindows,
        nint foregroundHwnd,
        int maxGroups = 5,
        IReadOnlyList<string>? mruGroupKeys = null)
    {
        if (topLevelWindows is null || topLevelWindows.Count == 0) return [];

        string? activeGroupKey = null;
        if (foregroundHwnd != 0)
        {
            var fg = topLevelWindows.FirstOrDefault(w => w.Hwnd == foregroundHwnd);
            if (fg is not null)
            {
                activeGroupKey = ResolveGroupKey(fg);
            }
        }

        var orderedKeys = new List<string>();
        var grouped = new Dictionary<string, List<WindowInfo>>(StringComparer.OrdinalIgnoreCase);

        foreach (var w in topLevelWindows)
        {
            string key = ResolveGroupKey(w);
            if (!string.IsNullOrEmpty(activeGroupKey)
                && string.Equals(key, activeGroupKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!grouped.TryGetValue(key, out var list))
            {
                list = [];
                grouped[key] = list;
                orderedKeys.Add(key);
            }
            list.Add(w);
        }

        if (mruGroupKeys is { Count: > 0 })
        {
            var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < mruGroupKeys.Count; i++)
            {
                rank.TryAdd(mruGroupKeys[i], i);
            }
            orderedKeys = orderedKeys
                .OrderBy(k => rank.TryGetValue(k, out int r) ? r : int.MaxValue)
                .ToList();
        }

        var result = new List<StageAppGroup>(Math.Min(maxGroups, orderedKeys.Count));
        foreach (string key in orderedKeys)
        {
            if (result.Count >= maxGroups) break;
            var wins = grouped[key];
            var lead = wins[0];
            string procStem = string.IsNullOrWhiteSpace(lead.ExecutablePath)
                ? string.Empty
                : System.IO.Path.GetFileNameWithoutExtension(lead.ExecutablePath);
            string resolved = TahoeDesk.Core.MenuEngine.FriendlyAppNameResolver.Resolve(procStem, lead.ClassName, lead.Title);
            string appName = !string.IsNullOrWhiteSpace(resolved) && !string.Equals(resolved, procStem, StringComparison.OrdinalIgnoreCase)
                ? resolved
                : (string.IsNullOrWhiteSpace(lead.AppDisplayName) ? lead.Title : lead.AppDisplayName);
            string title = string.IsNullOrWhiteSpace(lead.Title) ? appName : lead.Title;
            result.Add(new StageAppGroup(
                key,
                appName,
                lead.ExecutablePath,
                title,
                wins.Select(x => x.Hwnd).ToList(),
                wins.Any(x => x.IsFlashing)));
        }

        return result;
    }

    public static string ResolveGroupKey(WindowInfo win)
    {
        if (!string.IsNullOrWhiteSpace(win.ExecutablePath)) return win.ExecutablePath.Trim();
        if (!string.IsNullOrWhiteSpace(win.AppDisplayName)) return win.AppDisplayName.Trim();
        return $"hwnd:{win.Hwnd}";
    }
}
