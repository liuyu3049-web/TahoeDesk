using TahoeDesk.Core.Config;
using TahoeDesk.Core.Shell;
using Xunit;

namespace TahoeDesk.Core.Tests.Shell;

public sealed class HotCornerAndShortcutTests
{
    [Fact]
    public void HotCornerStateMachine_RespectsDwellDelayAndExitHysteresis()
    {
        var sm = new HotCornerStateMachine();
        var mon = new ScreenRect(0, 0, 2560, 1440);
        var cfg = new HotCornerConfig(
            TopLeft: HotCornerAction.MissionControl,
            TopRight: HotCornerAction.NotificationCenter,
            BottomLeft: HotCornerAction.Launchpad,
            BottomRight: HotCornerAction.ShowDesktop,
            DelayMs: 250);

        // Entering top-left corner starts dwell clock (does not fire immediately)
        Assert.Equal(HotCornerAction.None, sm.Step(2, 2, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 1000));
        Assert.Equal(HotCornerAction.None, sm.Step(2, 2, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 1200));

        // After 250ms dwell -> fires MissionControl once
        Assert.Equal(HotCornerAction.MissionControl, sm.Step(2, 2, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 1260));

        // Staying inside corner or within 48px hysteresis does NOT refire
        Assert.Equal(HotCornerAction.None, sm.Step(2, 2, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 1800));
        Assert.Equal(HotCornerAction.None, sm.Step(20, 20, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 2200));

        // Leaving beyond 48px re-arms the corner
        Assert.Equal(HotCornerAction.None, sm.Step(100, 100, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 2300));
        Assert.Equal(HotCornerAction.None, sm.Step(1, 1, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 2400));
        Assert.Equal(HotCornerAction.MissionControl, sm.Step(1, 1, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 2700));
    }

    [Fact]
    public void HotCornerStateMachine_SuppressesDuringFullscreenOrMouseDrag()
    {
        var sm = new HotCornerStateMachine();
        var mon = new ScreenRect(0, 0, 1920, 1080);
        var cfg = new HotCornerConfig(HotCornerAction.Launchpad, HotCornerAction.None, HotCornerAction.None, HotCornerAction.ShowDesktop, DelayMs: 150);

        // Suppressed when fullscreen game/video is active
        Assert.Equal(HotCornerAction.None, sm.Step(1919, 1079, mon, cfg, isFullscreenActive: true, isMouseButtonDown: false, nowMs: 1000));
        Assert.Equal(HotCornerAction.None, sm.Step(1919, 1079, mon, cfg, isFullscreenActive: true, isMouseButtonDown: false, nowMs: 2000));

        // Suppressed while dragging a window (mouse button held down)
        Assert.Equal(HotCornerAction.None, sm.Step(1919, 1079, mon, cfg, isFullscreenActive: false, isMouseButtonDown: true, nowMs: 2100));
        Assert.Equal(HotCornerAction.None, sm.Step(1919, 1079, mon, cfg, isFullscreenActive: false, isMouseButtonDown: true, nowMs: 3000));

        // Fires cleanly once released and dwelling normally
        Assert.Equal(HotCornerAction.None, sm.Step(1919, 1079, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 3100));
        Assert.Equal(HotCornerAction.ShowDesktop, sm.Step(1919, 1079, mon, cfg, isFullscreenActive: false, isMouseButtonDown: false, nowMs: 3300));
    }

    [Fact]
    public void WinKeyStateMachine_MarkChordOccurred_PreventsLaunchpadAfterWinDigitShortcut()
    {
        var sm = new WinKeyStateMachine();
        Assert.Equal(WinKeyAction.PassThrough, sm.OnKeyDown(WinKeyStateMachine.VkLWin, false, true, false));
        Assert.True(sm.IsWinHeld);

        // Simulate Win+1 intercept marking chord
        sm.MarkChordOccurred();
        Assert.Equal(WinKeyAction.PassThrough, sm.OnKeyUp(WinKeyStateMachine.VkLWin, false, true, false));
        Assert.False(sm.IsWinHeld);
    }
}
