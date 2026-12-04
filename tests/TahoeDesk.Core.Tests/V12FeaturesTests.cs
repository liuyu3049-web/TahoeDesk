using System;
using System.Linq;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Discovery;
using TahoeDesk.Core.Search;
using TahoeDesk.Core.Shell;
using Xunit;

namespace TahoeDesk.Core.Tests;

public sealed class V12FeaturesTests
{
    [Theory]
    [InlineData("0xff", "255")]
    [InlineData("0b1010", "10")]
    [InlineData("32px to rem", "2rem")]
    [InlineData("100 c to f", "212 °F")]
    [InlineData("2 gb to mb", "2048 MB")]
    [InlineData("1000 m to km", "1 km")]
    public void UnitConverter_ConvertsCommonFormats(string query, string expectedResult)
    {
        bool ok = UnitConverter.TryConvert(query, out string res, out string sub);
        Assert.True(ok);
        Assert.Equal(expectedResult, res);
        Assert.NotEmpty(sub);
    }

    [Fact]
    public void UnitConverter_QuickCurrencyShorthand_ConvertsUsdToCny()
    {
        bool ok = UnitConverter.TryConvert("10 usd", out string res, out _);
        Assert.True(ok);
        Assert.StartsWith("¥", res);
    }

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
    public void WindowTilingService_ComputesNonOverlappingHalvesAndThirds()
    {
        var wa = new ScreenRect(0, 28, 1920, 1080);
        var left = WindowTilingService.ComputeTargetRect(wa, WindowTilePreset.LeftHalf, gapPx: 8);
        var right = WindowTilingService.ComputeTargetRect(wa, WindowTilePreset.RightHalf, gapPx: 8);
        Assert.True(left.Right < right.Left);
        Assert.Equal(wa.Top + 8, left.Top);
        Assert.Equal(wa.Bottom - 8, right.Bottom);

        var t1 = WindowTilingService.ComputeTargetRect(wa, WindowTilePreset.LeftThird, gapPx: 8);
        var t2 = WindowTilingService.ComputeTargetRect(wa, WindowTilePreset.CenterThird, gapPx: 8);
        var t3 = WindowTilingService.ComputeTargetRect(wa, WindowTilePreset.RightThird, gapPx: 8);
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
    public void SpotlightSearchEngine_V2SupportsClipboardFilterAndUnitConversion()
    {
        var engine = new SpotlightSearchEngine();
        var store = new ClipboardHistoryStore();
        store.AddText("TahoeDesk Liquid Glass");

        var clipResults = engine.Search("", [], [], clipboardItems: store.GetSnapshot(), filter: SpotlightFilterMode.Clipboard);
        Assert.Single(clipResults);
        Assert.Equal(SpotlightResultKind.Clipboard, clipResults[0].Kind);

        var unitResults = engine.Search("32px to rem", [], []);
        Assert.Contains(unitResults, r => r.Kind == SpotlightResultKind.UnitConversion && r.Title == "2rem");

        var cmdResults = engine.Search("纯净桌面", [], []);
        Assert.Contains(cmdResults, r => r.Kind == SpotlightResultKind.SystemCommand && r.Id == "cmd:toggle-desktop-icons");
    }

    [Fact]
    public void GlassSettings_DefaultV5HasExpectedNewFeatureDefaults()
    {
        var def = GlassSettings.Default;
        Assert.Equal(5, def.SettingsSchemaVersion);
        Assert.Equal(GlassTintStyle.Clear, def.GlassTint);
        Assert.True(def.EnableDynamicIsland);
        Assert.True(def.EnableClipboardHistory);
        Assert.True(def.EnableFileShelf);
        Assert.True(def.EnableWindowTiling);
        Assert.True(def.EnableQuickLook);
        Assert.False(def.EnableStandByScreenSaver);
    }
}
