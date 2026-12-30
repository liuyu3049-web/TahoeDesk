using System.Linq;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using Xunit;

namespace TahoeDesk.Core.Tests.Discovery;

public sealed class DockModelCoordinatorTests
{
    [Fact]
    public void BuildDockItems_OrdersThreeSections_ExplorerAndLaunchpadLeft_RecycleBinRight()
    {
        var settings = GlassSettings.Default with
        {
            PinnedAppPaths = [@"C:\App\Code.exe"],
            PinnedFolderPaths = [@"C:\Users\Me\Downloads"]
        };
        var running = new[]
        {
            new WindowInfo(10, 100, @"C:\App\Code.exe", "VS Code", "main.cs", "Chrome_WidgetWin_1", false, false),
            new WindowInfo(20, 200, @"C:\App\Chrome.exe", "Chrome", "Tab", "Chrome_WidgetWin_1", false, false)
        };

        var items = DockModelCoordinator.BuildDockItems(settings, running, [], new RecycleBinStatus(false, 3, 1024));

        Assert.Equal(DockItemKind.Explorer, items[0].Kind);
        Assert.Equal("此电脑", items[0].Title);
        Assert.Equal(DockItemKind.Launchpad, items[1].Kind);
        Assert.Equal("启动台", items[1].Title);
        Assert.Equal(DockItemKind.RecycleBin, items[^1].Kind);
        Assert.Equal("回收站", items[^1].Title);

        var code = items.Single(i => i.TargetPath == @"C:\App\Code.exe");
        Assert.Equal(DockSection.PinnedApps, code.Section);
        Assert.True(code.IsPinned);
        Assert.True(code.IsRunning);
        Assert.Single(code.OpenWindowHandles);

        var chrome = items.Single(i => i.TargetPath == @"C:\App\Chrome.exe");
        Assert.Equal(DockSection.RunningOrRecent, chrome.Section);
        Assert.False(chrome.IsPinned);
        Assert.True(chrome.IsRunning);
    }

    [Fact]
    public void BuildDockItems_DeduplicatesMultipleWindowsOfSameApp_AndPropagatesFlashing()
    {
        var running = new[]
        {
            new WindowInfo(10, 100, @"C:\App\WeChat.exe", "微信", "聊天1", "WeChatMainWndForPC", false, false),
            new WindowInfo(11, 100, @"c:\app\wechat.exe", "微信", "聊天2", "WeChatMainWndForPC", false, true)
        };

        var items = DockModelCoordinator.BuildDockItems(GlassSettings.Default, running, [], new RecycleBinStatus(true, 0, 0));
        var wechat = items.Single(i => i.Section == DockSection.RunningOrRecent);
        Assert.Equal(2, wechat.OpenWindowHandles.Count);
        Assert.True(wechat.IsFlashing);
    }

    [Fact]
    public void BuildDockItems_LimitsRecentUnpinnedAppsToThree_WhenShowRecentAppsTrue()
    {
        var settings = GlassSettings.Default with { ShowRecentApps = true };
        var recents = new[] { @"C:\a.exe", @"C:\b.exe", @"C:\c.exe", @"C:\d.exe" };
        var items = DockModelCoordinator.BuildDockItems(settings, [], recents, new RecycleBinStatus(true, 0, 0));
        var middle = items.Where(i => i.Section == DockSection.RunningOrRecent).ToList();
        Assert.Equal(3, middle.Count);
        Assert.All(middle, m => Assert.False(m.IsRunning));
    }

    [Fact]
    public void BuildDockItems_HidesRecentApps_WhenShowRecentAppsFalse()
    {
        var settings = GlassSettings.Default with { ShowRecentApps = false };
        var recents = new[] { @"C:\a.exe", @"C:\b.exe" };
        var items = DockModelCoordinator.BuildDockItems(settings, [], recents, new RecycleBinStatus(true, 0, 0));
        Assert.DoesNotContain(items, i => i.Section == DockSection.RunningOrRecent);
    }

    [Fact]
    public void AreEquivalent_ReturnsTrueForUnchangedSnapshots_FalseWhenRunningOrRecycleBinChanges()
    {
        var a = DockModelCoordinator.BuildDockItems(GlassSettings.Default, [], [], new RecycleBinStatus(true, 0, 0));
        var b = DockModelCoordinator.BuildDockItems(GlassSettings.Default, [], [], new RecycleBinStatus(true, 0, 0));
        var c = DockModelCoordinator.BuildDockItems(GlassSettings.Default, [], [], new RecycleBinStatus(false, 1, 128));

        Assert.True(DockModelCoordinator.AreEquivalent(a, b));
        Assert.False(DockModelCoordinator.AreEquivalent(a, c));
    }

    [Fact]
    public void BuildDockItems_PreservesStableOrder_WhenClickedAppMovesToFrontOfZOrder()
    {
        var order = new[] { @"C:\App\Terminal.exe", @"C:\App\WeChat.exe", @"C:\App\Codex.exe" };
        // User clicked Codex -> EnumWindows now returns Codex FIRST in Z-order!
        var runningAfterClick = new[]
        {
            new WindowInfo(30, 300, @"C:\App\Codex.exe", "Codex", "Codex", "W", false, false),
            new WindowInfo(10, 100, @"C:\App\Terminal.exe", "终端", "PS", "W", false, false),
            new WindowInfo(20, 200, @"C:\App\WeChat.exe", "微信", "微信", "W", false, false)
        };

        var items = DockModelCoordinator.BuildDockItems(
            GlassSettings.Default,
            runningAfterClick,
            [],
            new RecycleBinStatus(true, 0, 0),
            stableRunningOrder: order);

        var middle = items.Where(i => i.Section == DockSection.RunningOrRecent).Select(i => i.TargetPath).ToList();
        Assert.Equal(order, middle);
    }

    [Fact]
    public void BuildDockItems_UnifiesPinnedWpsWithUpdatedVersionAndWpsOfficeBinary()
    {
        var settings = GlassSettings.Default with
        {
            PinnedAppPaths = [@"C:\EXE\WPS Office\12.1.0.30321\office6\wps.exe"]
        };
        var running = new[]
        {
            new WindowInfo(42, 420, @"C:\EXE\WPS Office\12.1.0.30810\office6\wps.exe", "WPS Office", "需求表.docx - WPS Office", "OpusApp", false, false),
            new WindowInfo(43, 421, @"C:\EXE\WPS Office\12.1.0.30810\office6\wpsoffice.exe", "WPS Office", "WPS 首页", "Qt5QWindow", false, false)
        };

        var items = DockModelCoordinator.BuildDockItems(settings, running, [@"C:\EXE\WPS Office\ksolaunch.exe"], new RecycleBinStatus(true, 0, 0));

        var pinnedWps = items.Single(i => i.Section == DockSection.PinnedApps && i.Kind == DockItemKind.Application);
        Assert.True(pinnedWps.IsRunning);
        Assert.Equal(2, pinnedWps.OpenWindowHandles.Count);
        Assert.Equal(@"C:\EXE\WPS Office\12.1.0.30810\office6\wps.exe", pinnedWps.TargetPath);
        Assert.DoesNotContain(items, i => i.Section == DockSection.RunningOrRecent);
    }

    [Fact]
    public void BuildDockItems_UnifiesVersionedAutoUpdatedAppFolders()
    {
        var settings = GlassSettings.Default with
        {
            PinnedAppPaths = [@"C:\Users\Me\AppData\Local\Discord\app-1.0.9162\Discord.exe"]
        };
        var running = new[]
        {
            new WindowInfo(50, 500, @"C:\Users\Me\AppData\Local\Discord\app-1.0.9175\Discord.exe", "Discord", "Discord", "Chrome_WidgetWin_1", false, false)
        };

        var items = DockModelCoordinator.BuildDockItems(settings, running, [], new RecycleBinStatus(true, 0, 0));
        var pinned = items.Single(i => i.Section == DockSection.PinnedApps && i.Kind == DockItemKind.Application);
        Assert.True(pinned.IsRunning);
        Assert.Single(pinned.OpenWindowHandles);
        Assert.DoesNotContain(items, i => i.Section == DockSection.RunningOrRecent);
    }
}
