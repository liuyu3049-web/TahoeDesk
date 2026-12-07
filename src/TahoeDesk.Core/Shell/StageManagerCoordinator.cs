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

public sealed record StageCardPlacement(
    double ThumbWidthDip,
    double ThumbHeightDip,
    double TopDip,
    double VerticalOffsetNorm);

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

    /// <summary>
    /// Computes authentic macOS Stage Manager proportional card sizes and vertical placements.
    /// Every thumbnail's width and height is proportional to its real window dimensions (NOT uniform),
    /// while capping extreme outliers and scaling uniformly if needed to stay clear of MenuBar and Dock.
    /// </summary>
    public static IReadOnlyList<StageCardPlacement> ComputeProportionalLayout(
        IReadOnlyList<(double WidthDip, double HeightDip)> windowSizesDip,
        double monitorTopDip,
        double monitorWidthDip,
        double monitorHeightDip)
    {
        if (windowSizesDip is null || windowSizesDip.Count == 0) return [];

        double monW = Math.Max(800.0, monitorWidthDip);
        double monH = Math.Max(540.0, monitorHeightDip);

        double maxThumbW = Math.Clamp(monW * 0.125, 148.0, 212.0);
        double maxThumbH = Math.Clamp(monH * 0.148, 108.0, 160.0);
        const double minShortSide = 46.0;
        const double minLongSide = 68.0;

        // Uniform physical scale so larger windows genuinely appear larger than smaller windows
        double baseScale = maxThumbW / monW;

        var rawSizes = new (double W, double H)[windowSizesDip.Count];
        for (int i = 0; i < windowSizesDip.Count; i++)
        {
            double winW = windowSizesDip[i].WidthDip;
            double winH = windowSizesDip[i].HeightDip;
            if (winW < 80 || winH < 80)
            {
                // Sensible default fallback if window bounds are unavailable
                winW = monW * 0.62;
                winH = monH * 0.62;
            }

            double w = winW * baseScale;
            double h = winH * baseScale;

            // Enforce minimum readable size while preserving aspect ratio
            double shortSide = Math.Min(w, h);
            double longSide = Math.Max(w, h);
            double upScale = 1.0;
            if (shortSide < minShortSide) upScale = Math.Max(upScale, minShortSide / shortSide);
            if (longSide < minLongSide) upScale = Math.Max(upScale, minLongSide / longSide);
            if (upScale > 1.0)
            {
                w *= upScale;
                h *= upScale;
            }

            // Cap to left-strip bounds while preserving aspect ratio
            double downScale = Math.Min(1.0, Math.Min(maxThumbW / w, maxThumbH / h));
            w *= downScale;
            h *= downScale;

            rawSizes[i] = (w, h);
        }

        double topSafe = 38.0;
        double bottomSafe = 96.0;
        double usableH = Math.Max(220.0, monH - topSafe - bottomSafe);
        double gap = 18.0;

        double sumH = 0;
        for (int i = 0; i < rawSizes.Length; i++) sumH += rawSizes[i].H;
        double totalH = sumH + Math.Max(0, rawSizes.Length - 1) * gap;

        if (totalH > usableH)
        {
            // Gently tighten gap first, then shrink cards uniformly so relative proportions remain exact
            gap = 12.0;
            totalH = sumH + Math.Max(0, rawSizes.Length - 1) * gap;
            if (totalH > usableH)
            {
                double availForCards = Math.Max(120.0, usableH - Math.Max(0, rawSizes.Length - 1) * gap);
                double fit = availForCards / Math.Max(1.0, sumH);
                for (int i = 0; i < rawSizes.Length; i++)
                {
                    rawSizes[i] = (Math.Max(36.0, rawSizes[i].W * fit), Math.Max(36.0, rawSizes[i].H * fit));
                }
                sumH = 0;
                for (int i = 0; i < rawSizes.Length; i++) sumH += rawSizes[i].H;
                totalH = sumH + Math.Max(0, rawSizes.Length - 1) * gap;
            }
        }

        double startTop = monitorTopDip + topSafe + Math.Max(0.0, (usableH - totalH) * 0.48);
        double monitorCenterY = monitorTopDip + monH * 0.5;
        double halfSpan = Math.Max(120.0, monH * 0.40);

        var placements = new List<StageCardPlacement>(rawSizes.Length);
        double curY = startTop;
        for (int i = 0; i < rawSizes.Length; i++)
        {
            double w = Math.Round(rawSizes[i].W);
            double h = Math.Round(rawSizes[i].H);
            double centerY = curY + h * 0.5;
            double vNorm = Math.Clamp((centerY - monitorCenterY) / halfSpan, -1.0, 1.0);
            placements.Add(new StageCardPlacement(w, h, Math.Round(curY), vNorm));
            curY += h + gap;
        }

        return placements;
    }
}
