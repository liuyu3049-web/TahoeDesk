using System;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Search;
using TahoeDesk.Core.Shell;
using Xunit;

namespace TahoeDesk.Core.Tests;

public sealed class V12FeaturesTests
{
    [Fact]
    public void ClipboardHistoryStore_DeduplicatesAndCapsRingBuffer()
    {
        var store = new ClipboardHistoryStore(maxItems: 5);
        store.AddText("first");
        store.AddText("https://example.com");
        store.AddText("first"); // moves back to top

        var snap = store.GetSnapshot();
        Assert.Equal(2, snap.Count);
        Assert.Equal("first", snap[0].FullText);
        Assert.Equal(ClipboardEntryKind.Link, snap[1].Kind);

        for (int i = 0; i < 10; i++) store.AddText($"item-{i}");
        Assert.Equal(5, store.GetSnapshot().Count);
    }

    [Fact]
    public void ShakeDetector_TriggersOnRapidHorizontalReversalsWhileDragging()
    {
        var detector = new ShakeDetector();
        detector.OnDragStart(500, 1000);
        Assert.False(detector.OnMove(560, 1050)); // right
        Assert.False(detector.OnMove(490, 1100)); // rev 1 (left)
        Assert.False(detector.OnMove(560, 1150)); // rev 2 (right)
        Assert.True(detector.OnMove(490, 1200));  // rev 3 (left) -> trigger!
        // Cooldown prevents immediate re-trigger
        Assert.False(detector.OnMove(560, 1250));
        detector.OnDragEnd();
    }

    [Fact]
    public void WindowTilingService_ComputesNonOverlappingHalvesAndThirdsWithinSafeArea()
    {
        // Simulated monitor with 28px top MenuBar and 88px bottom Dock clearance
        var safeArea = new ScreenRect(0, 30, 1920, 1080 - 88);
        var left = WindowTilingService.ComputeTargetRect(safeArea, WindowTilePreset.LeftHalf, gapPx: 8);
        var right = WindowTilingService.ComputeTargetRect(safeArea, WindowTilePreset.RightHalf, gapPx: 8);
        Assert.True(left.Right < right.Left);
        Assert.True(left.Top >= 38);
        Assert.True(right.Bottom <= 1080 - 88 - 8);

        var t1 = WindowTilingService.ComputeTargetRect(safeArea, WindowTilePreset.LeftThird, gapPx: 8);
        var t2 = WindowTilingService.ComputeTargetRect(safeArea, WindowTilePreset.CenterThird, gapPx: 8);
        var t3 = WindowTilingService.ComputeTargetRect(safeArea, WindowTilePreset.RightThird, gapPx: 8);
        Assert.True(t1.Right < t2.Left);
        Assert.True(t2.Right < t3.Left);
    }

    [Fact]
    public void DockModelCoordinator_ExtractsProgressFromWindowTitle()
    {
        var win = new WindowInfo(1, 100, @"C:\app.exe", "Edge", "Downloading archive.zip - 64%", "Chrome_WidgetWin_1", false, false);
        int? pct = DockModelCoordinator.ExtractProgressPercent([win]);
        Assert.Equal(64, pct);

        var normal = new WindowInfo(2, 101, @"C:\app.exe", "Note", "Readme.md", "Notepad", false, false);
        Assert.Null(DockModelCoordinator.ExtractProgressPercent([normal]));
    }

    [Fact]
    public void SpotlightSearchEngine_V2SupportsClipboardFilter()
    {
        var engine = new SpotlightSearchEngine();
        var store = new ClipboardHistoryStore();
        store.AddText("TahoeDesk Liquid Glass");

        var clipResults = engine.Search("", [], [], clipboardItems: store.GetSnapshot(), filter: SpotlightFilterMode.Clipboard);
        Assert.Single(clipResults);
        Assert.Equal(SpotlightResultKind.Clipboard, clipResults[0].Kind);
    }

    [Fact]
    public void GlassSettings_DefaultV5HasExpectedNewFeatureDefaults()
    {
        var def = GlassSettings.Default;
        Assert.True(def.SettingsSchemaVersion >= 5);
        Assert.Equal(GlassTintStyle.Clear, def.GlassTint);
        Assert.True(def.EnableDynamicIsland);
        Assert.True(def.EnableClipboardHistory);
        Assert.True(def.EnableFileShelf);
        Assert.True(def.EnableWindowTiling);
        Assert.True(def.EnableQuickLook);
        Assert.False(def.EnableStandByScreenSaver);
        Assert.InRange(def.WindowOpacity, 0.45, 1.0);
    }

    [Fact]
    public void TaskbarPinnedAppsImporter_ExtractsOrderedShortcutsAndAumidsAcrossEvenAndOddOffsets()
    {
        // Build a synthetic blob mimicking real Windows 11 Taskband\Favorites with odd-aligned UTF-16LE strings + PIDL prefixes
        byte[] evenPart = System.Text.Encoding.Unicode.GetBytes("hdr\0쒃UMicrosoft Edge.lnk\0pad\0");
        byte[] oddPad = [0x5A]; // shift remaining UTF-16LE strings onto an ODD byte offset!
        byte[] oddPart = System.Text.Encoding.Unicode.GetBytes("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App\0岖㫘 微信.lnk\0");
        byte[] blob = new byte[evenPart.Length + oddPad.Length + oddPart.Length];
        Buffer.BlockCopy(evenPart, 0, blob, 0, evenPart.Length);
        Buffer.BlockCopy(oddPad, 0, blob, evenPart.Length, oddPad.Length);
        Buffer.BlockCopy(oddPart, 0, blob, evenPart.Length + oddPad.Length, oddPart.Length);

        var tokens = TaskbarPinnedAppsImporter.ExtractOrderedFavoriteTokens(blob, ["Microsoft Edge.lnk", "微信.lnk"]);

        Assert.Equal(3, tokens.Count);
        Assert.False(tokens[0].IsAumid);
        Assert.Equal("Microsoft Edge.lnk", tokens[0].Value);
        Assert.True(tokens[1].IsAumid);
        Assert.Equal("Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", tokens[1].Value);
        Assert.False(tokens[2].IsAumid);
        Assert.Equal("微信.lnk", tokens[2].Value);

        var merged = TaskbarPinnedAppsImporter.MergePinnedApps(
            [@"C:\Apps\Edge.exe"],
            [@"C:\Windows\explorer.exe", @"C:\Apps\Edge.exe", @"shell:AppsFolder\Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", @"C:\Apps\WeChat.exe"],
            out int added);

        Assert.Equal(2, added);
        Assert.Equal(3, merged.Count);
        Assert.DoesNotContain(merged, p => p.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RecycleBinService_QueryDoesNotThrowAndReturnsValidStatus()
    {
        var status = new RecycleBinService().Query();
        Assert.True(status.ItemCount >= 0);
        Assert.True(status.TotalBytes >= 0);
        Assert.Equal(status.ItemCount == 0, status.IsEmpty);
    }

    [Fact]
    public void DockModelCoordinator_NeverShowsExplorerInRecentApps()
    {
        var settings = GlassSettings.Default with { ShowRecentApps = true, PinnedAppPaths = [] };
        var items = DockModelCoordinator.BuildDockItems(
            settings,
            runningWindows: [],
            recentAppPaths: [@"C:\Windows\explorer.exe", @"C:\Apps\Code.exe"],
            recycleBin: new RecycleBinStatus(true, 0, 0));

        Assert.DoesNotContain(items, i => i.Id.StartsWith("recent:", StringComparison.OrdinalIgnoreCase)
            && (i.TargetPath?.EndsWith("explorer.exe", StringComparison.OrdinalIgnoreCase) == true));
        Assert.Contains(items, i => i.Id.StartsWith("recent:", StringComparison.OrdinalIgnoreCase)
            && (i.TargetPath?.EndsWith("Code.exe", StringComparison.OrdinalIgnoreCase) == true));
    }
}
