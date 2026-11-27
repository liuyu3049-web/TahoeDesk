using TahoeDesk.Core.Notifications;
using Xunit;

namespace TahoeDesk.Core.Tests.Notifications;

public sealed class NotificationCooldownTests
{
    [Fact]
    public void TryAcquire_ThrottlesSameAppWithinCooldownAndAllowsOtherApps()
    {
        var tracker = new NotificationCooldownTracker(cooldownMs: 8000);

        Assert.True(tracker.TryAcquire(@"C:\Program Files\Tencent\Weixin\Weixin.exe", 10_000));
        // Repeated tray blink 500ms later is suppressed
        Assert.False(tracker.TryAcquire(@"C:\Program Files\Tencent\Weixin\Weixin.exe", 10_500));
        // Different app (中建通) notifies immediately
        Assert.True(tracker.TryAcquire(@"C:\EXE\cscec\cscec.exe", 10_500));
        // After cooldown elapses, WeChat can notify again
        Assert.True(tracker.TryAcquire(@"C:\Program Files\Tencent\Weixin\Weixin.exe", 18_001));
    }

    [Fact]
    public void Reset_AllowsImmediateRenotificationAfterUserReadsMessages()
    {
        var tracker = new NotificationCooldownTracker(cooldownMs: 8000);

        Assert.True(tracker.TryAcquire(@"C:\EXE\cscec\cscec.exe", 10_000));
        tracker.Reset(@"C:\EXE\cscec\cscec.exe");
        Assert.True(tracker.TryAcquire(@"C:\EXE\cscec\cscec.exe", 11_000));
    }

    [Fact]
    public void FormatMessageSubtitle_UsesTooltipWhenInformativeOtherwiseCleanFallback()
    {
        Assert.Equal("收到新消息 · 点击查看", NotificationCooldownTracker.FormatMessageSubtitle("微信", "微信"));
        Assert.Equal("收到新消息 · 点击查看", NotificationCooldownTracker.FormatMessageSubtitle("微信", "   "));
        Assert.Equal("中建通 · 您有 2 条未读消息", NotificationCooldownTracker.FormatMessageSubtitle("中建通", "中建通\r\n您有 2 条未读消息"));
    }

    [Fact]
    public void WindowsToastWatcher_ParsesAntigravityAndCodexToastLinesCleanly()
    {
        var agy = WindowsToastWatcher.ParseToastLines(["新通知", "Antigravity", "Antigravity", "Agent finished: Windows Mac-Style Desktop App", "关闭"]);
        Assert.NotNull(agy);
        Assert.Equal("Antigravity", agy!.AppName);
        Assert.Equal("Agent finished: Windows Mac-Style Desktop App", agy.Body);

        var codex = WindowsToastWatcher.ParseToastLines(["New notification", "Codex", "Approval required", "Run command: git push", "Close"]);
        Assert.NotNull(codex);
        Assert.Equal("Codex", codex!.AppName);
        Assert.Equal("Approval required · Run command: git push", codex.Body);
    }

    [Fact]
    public void WindowsToastWatcher_ParsesRealWpnToastXmlForAntigravityAndCodex()
    {
        var agyDone = WindowsToastWatcher.ParseToastXml(
            "electron.app.Antigravity",
            "<toast><visual><binding template=\"ToastGeneric\"><text>Antigravity</text><text>Agent finished: TahoeDesk</text></binding></visual></toast>");
        Assert.NotNull(agyDone);
        Assert.Equal("Antigravity", agyDone!.AppName);
        Assert.Equal("Agent finished: TahoeDesk", agyDone.Body);

        var agyApproval = WindowsToastWatcher.ParseToastXml(
            "electron.app.Antigravity",
            "<toast><visual><binding template=\"ToastGeneric\"><text>Requesting your permission:</text><text>git push origin main</text></binding></visual></toast>");
        Assert.NotNull(agyApproval);
        Assert.Equal("Antigravity", agyApproval!.AppName);
        Assert.Equal("Requesting your permission: · git push origin main", agyApproval.Body);

        var codexDone = WindowsToastWatcher.ParseToastXml(
            "OpenAI.Codex_2p2nqsd0c76g0!App",
            "<toast launch=\"type=click&amp;tag=17454233291698585742\"><visual><binding template=\"ToastGeneric\"><text>修改申报书</text><text>已完成全部修改并核对排版</text></binding></visual></toast>");
        Assert.NotNull(codexDone);
        Assert.Equal("Codex", codexDone!.AppName);
        Assert.Equal("修改申报书 · 已完成全部修改并核对排版", codexDone.Body);

        Assert.Equal("Gemini", WindowsToastWatcher.ResolveFriendlyAppNameFromPrimaryId("com.google.gemini.windows"));
        Assert.Equal("Windows PowerShell", WindowsToastWatcher.ResolveFriendlyAppNameFromPrimaryId(@"{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\WindowsPowerShell\v1.0\powershell.exe"));
    }
}
