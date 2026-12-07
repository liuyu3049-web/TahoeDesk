using System;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Notifications;
using TahoeDesk.Core.Shell;
using Xunit;

namespace TahoeDesk.Core.Tests.Notifications;

public sealed class NotificationHistoryAndStageTests
{
    [Fact]
    public void NotificationHistoryStore_DeduplicatesBoundsDismissesAndClears()
    {
        var store = new NotificationHistoryStore(maxItems: 5);
        var t0 = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(8));

        var first = store.Add("Antigravity", "Agent finished", @"C:\Apps\Antigravity.exe", 101, "electron.app.Antigravity", t0);
        // Immediate duplicate within 10s collapses
        var dup = store.Add("Antigravity", "Agent finished", @"C:\Apps\Antigravity.exe", 101, "electron.app.Antigravity", t0.AddSeconds(3));
        Assert.Equal(first.Id, dup.Id);
        Assert.Equal(1, store.Count);

        store.Add("Codex", "Approval required", null, 0, "OpenAI.Codex", t0.AddSeconds(15));
        Assert.Equal(2, store.Count);
        Assert.Equal("Codex", store.GetSnapshot()[0].AppName);

        Assert.True(store.Dismiss(first.Id));
        Assert.Equal(1, store.Count);

        store.ClearAll();
        Assert.Equal(0, store.Count);

        Assert.Equal("刚刚", NotificationHistoryStore.FormatRelativeTime(t0, t0.AddSeconds(20)));
        Assert.Equal("5 分钟前", NotificationHistoryStore.FormatRelativeTime(t0, t0.AddMinutes(5)));
    }

    [Fact]
    public void StageManagerCoordinator_GroupsBackgroundAppsAndExcludesForeground()
    {
        var windows = new[]
        {
            new WindowInfo(1, 10, @"C:\Apps\Code.exe", "VS Code", "App.cs", "Chrome_WidgetWin_1", false, false),
            new WindowInfo(2, 10, @"C:\Apps\Code.exe", "VS Code", "Dock.cs", "Chrome_WidgetWin_1", false, false),
            new WindowInfo(3, 20, @"C:\Apps\Weixin.exe", "微信", "微信", "QtWindow", false, true),
            new WindowInfo(4, 30, @"C:\Apps\msedge.exe", "Microsoft Edge", "GitHub", "Chrome_WidgetWin_1", false, false),
            new WindowInfo(5, 30, @"C:\Apps\msedge.exe", "Microsoft Edge", "Docs", "Chrome_WidgetWin_1", false, false)
        };

        var groups = StageManagerCoordinator.BuildSideGroups(windows, foregroundHwnd: 1, maxGroups: 5);
        Assert.Equal(2, groups.Count);
        Assert.Equal("微信", groups[0].AppName);
        Assert.True(groups[0].IsFlashing);
        Assert.Single(groups[0].WindowHandles);

        Assert.Equal("Edge", groups[1].AppName);
        Assert.Equal(2, groups[1].WindowHandles.Count);
    }

    [Fact]
    public void StageManagerCoordinator_PromotesRecentlyMinimizedOrFocusedGroupToTop()
    {
        var windows = new[]
        {
            new WindowInfo(1, 10, @"C:\Apps\Code.exe", "VS Code", "App.cs", "Chrome_WidgetWin_1", false, false),
            new WindowInfo(2, 20, @"C:\Apps\A.exe", "AppA", "A", "W", false, false),
            new WindowInfo(3, 30, @"C:\Apps\B.exe", "AppB", "B", "W", false, false),
            new WindowInfo(4, 40, @"C:\Apps\C.exe", "AppC", "C", "W", false, false),
            new WindowInfo(5, 50, @"C:\Apps\D.exe", "AppD", "D", "W", false, false),
            new WindowInfo(6, 60, @"C:\Apps\E.exe", "AppE", "E", "W", false, false),
            new WindowInfo(7, 70, @"C:\Apps\Secondary.exe", "SecondaryApp", "Sub", "W", true, false)
        };

        var mru = new[] { StageManagerCoordinator.ResolveGroupKey(windows[6]) };
        var groups = StageManagerCoordinator.BuildSideGroups(windows, foregroundHwnd: 1, maxGroups: 5, mruGroupKeys: mru);

        Assert.Equal(5, groups.Count);
        Assert.Equal("SecondaryApp", groups[0].AppName);
        Assert.Equal((nint)7, groups[0].WindowHandles[0]);
    }

    [Fact]
    public void StageManagerCoordinator_ComputesProportionalNonUniformCardSizesAndPerspectiveOffsets()
    {
        var sizes = new (double WidthDip, double HeightDip)[]
        {
            (840, 780),   // medium square-ish
            (1040, 660),  // landscape terminal
            (380, 880),   // tall narrow vertical window
            (1560, 920),  // large wide window
            (860, 780)    // bottom medium square
        };

        var layout = StageManagerCoordinator.ComputeProportionalLayout(
            sizes,
            monitorTopDip: 0,
            monitorWidthDip: 1600,
            monitorHeightDip: 1000);

        Assert.Equal(5, layout.Count);

        // Tall narrow window must remain taller than wide and visibly narrower than the large wide window
        Assert.True(layout[2].ThumbHeightDip > layout[2].ThumbWidthDip * 1.5);
        Assert.True(layout[3].ThumbWidthDip > layout[2].ThumbWidthDip * 2.0);
        Assert.True(layout[3].ThumbWidthDip > layout[0].ThumbWidthDip * 1.3);

        // Perspective vertical offsets progress cleanly from negative (top) to positive (bottom)
        Assert.True(layout[0].VerticalOffsetNorm < -0.3);
        Assert.True(layout[4].VerticalOffsetNorm > 0.3);

        // Entire stack stays clear of top MenuBar (38) and bottom Dock (96)
        Assert.True(layout[0].TopDip >= 38);
        Assert.True(layout[^1].TopDip + layout[^1].ThumbHeightDip <= 1000 - 90);
    }

    [Fact]
    public void LiveSystemMetricsProvider_FormatsNetworkSpeedsCleanly()
    {
        Assert.Equal("512 B/s", LiveSystemMetricsProvider.FormatSpeed(512));
        Assert.Equal("12.5 KB/s", LiveSystemMetricsProvider.FormatSpeed(12.5 * 1024));
        Assert.Equal("2.50 MB/s", LiveSystemMetricsProvider.FormatSpeed(2.5 * 1024 * 1024));
    }
}
