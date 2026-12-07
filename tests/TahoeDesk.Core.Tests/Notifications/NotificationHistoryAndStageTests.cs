using System;
using TahoeDesk.Core.Diagnostics;
using TahoeDesk.Core.Notifications;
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
    public void LiveSystemMetricsProvider_FormatsNetworkSpeedsCleanly()
    {
        Assert.Equal("512 B/s", LiveSystemMetricsProvider.FormatSpeed(512));
        Assert.Equal("12.5 KB/s", LiveSystemMetricsProvider.FormatSpeed(12.5 * 1024));
        Assert.Equal("2.50 MB/s", LiveSystemMetricsProvider.FormatSpeed(2.5 * 1024 * 1024));
    }
}
