using System;
using System.Collections.Generic;
using TahoeDesk.Core.Config;
using TahoeDesk.Core.Glass;
using TahoeDesk.Core.Motion;
using TahoeDesk.Core.Shell;
using TahoeDesk.Core.StageManager;
using Xunit;

namespace TahoeDesk.Core.Tests;

public sealed class V13AtriumUpgradesTests
{
    [Fact]
    public void SpringConfig_UnderdampedPop_OvershootsAndSettlesAtTarget()
    {
        float x = 0f, v = 0f;
        float maxSeen = 0f;
        for (int i = 0; i < 120; i++)
        {
            SpringConfig.Pop.Step(ref x, ref v, 1.0f, 1f / 60f);
            if (x > maxSeen) maxSeen = x;
        }

        Assert.True(maxSeen > 1.02f, $"Expected Pop spring overshoot > 1.02, got {maxSeen}");
        Assert.True(SpringConfig.AtRest(x, v, 1.0f, 0.005f), $"Expected spring to settle near 1.0, got x={x}, v={v}");
    }

    [Fact]
    public void SpringConfig_CriticallyDamped_DoesNotOvershoot()
    {
        float x = 0f, v = 0f;
        for (int i = 0; i < 90; i++)
        {
            SpringConfig.Fade.Step(ref x, ref v, 1.0f, 1f / 60f);
            Assert.True(x <= 1.001f, $"Critically damped spring should not overshoot: x={x}");
        }
        Assert.True(SpringConfig.AtRest(x, v, 1.0f, 0.005f));
    }

    [Fact]
    public void HoverFollow_FastInSlowerOut_SettlesCleanly()
    {
        var follow = new HoverFollow();
        follow.Step(true, 100);
        float afterIn = follow.Step(true, 150);
        Assert.True(afterIn > 0.5f);

        for (double t = 200; t <= 1200; t += 50) follow.Step(true, t);
        Assert.Equal(1f, follow.Value);
        Assert.False(follow.Moving);

        for (double t = 1250; t <= 2600; t += 50) follow.Step(false, t);
        Assert.Equal(0f, follow.Value);
        Assert.False(follow.Moving);
    }

    [Fact]
    public void AdaptiveInkClassifier_DualThresholdHysteresis_PreventsMidGrayFlicker()
    {
        // Starting light ink: stays light in deadband [0.42, 0.50], flips dark above 0.50
        Assert.False(AdaptiveInkClassifier.NextDarkInk(false, 0.45f));
        Assert.False(AdaptiveInkClassifier.NextDarkInk(false, 0.50f));
        Assert.True(AdaptiveInkClassifier.NextDarkInk(false, 0.51f));

        // Starting dark ink: stays dark in deadband [0.42, 0.50], flips light below 0.42
        Assert.True(AdaptiveInkClassifier.NextDarkInk(true, 0.46f));
        Assert.True(AdaptiveInkClassifier.NextDarkInk(true, 0.42f));
        Assert.False(AdaptiveInkClassifier.NextDarkInk(true, 0.41f));
    }

    [Fact]
    public void AdaptiveInkFade_SmoothlyInterpolatesOver450Ms()
    {
        var fade = new AdaptiveInkFade();
        fade.SetTarget(0f, 1000, snap: true);
        Assert.Equal(0f, fade.ValueAt(1000));

        fade.SetTarget(1f, 1000);
        Assert.True(fade.IsMoving(1200));
        float mid = fade.ValueAt(1225);
        Assert.InRange(mid, 0.65f, 0.95f); // EaseOutCubic is > 0.5 at midpoint
        Assert.Equal(1f, fade.ValueAt(1460));
        Assert.False(fade.IsMoving(1460));
    }

    [Fact]
    public void ContinuousCornerProfile_ProducesValidG3ReachAndUnitCurve()
    {
        var (reach, a) = ContinuousCornerProfile.Compute(100f, 50f, 20f);
        Assert.Equal(32f, reach, 2);
        Assert.True(a >= 0.02f);

        var (x45, y45) = ContinuousCornerProfile.EvaluateUnitCorner(a, Math.PI / 4.0);
        Assert.InRange(x45, 0.70, 0.99);
        Assert.InRange(y45, 0.70, 0.99);
        Assert.Equal(x45, y45, 4);
    }

    [Fact]
    public void StageGroupCoordinator_SwitchMergeScrollAndOverlapAvoidance()
    {
        var coord = new StageGroupCoordinator();
        var wins = new List<StageWindowEntry>();
        for (int i = 1; i <= 8; i++)
        {
            wins.Add(new StageWindowEntry(new nint(i * 100), $"app{i}", $"Window {i}", $@"C:\app{i}.exe", new ScreenRect(100, 100, 900, 700)));
        }

        // Foreground window 100 -> 7 other groups in strip -> capacity 6 => HasMoreBelow = true
        var (visible, total, hasAbove, hasBelow) = coord.BuildStrip(wins, new nint(100), capacity: 6);
        Assert.Equal(7, total);
        Assert.Equal(6, visible.Count);
        Assert.False(hasAbove);
        Assert.True(hasBelow);

        // Scroll down by 1 -> HasMoreAbove = true, HasMoreBelow = false
        coord.StepScroll(-120, total, capacity: 6);
        var (_, _, hasAbove2, hasBelow2) = coord.BuildStrip(wins, new nint(100), capacity: 6);
        Assert.True(hasAbove2);
        Assert.False(hasBelow2);

        // Drag-merge window 200 into window 300's group
        string group300 = coord.GetOrAssignGroupId(wins[2]);
        Assert.True(coord.MergeWindowIntoGroup(new nint(200), group300));

        // Switch to merged group -> activates BOTH 200 and 300, parks others
        var (toActivate, toPark) = coord.SwitchToGroup(group300, wins, addToCurrentStage: false);
        Assert.Contains(new nint(200), toActivate);
        Assert.Contains(new nint(300), toActivate);
        Assert.Contains(new nint(100), toPark);

        // Shift+Click adds group 400 without parking existing stage
        string group400 = coord.GetOrAssignGroupId(wins[3]);
        var (addAct, addPark) = coord.SwitchToGroup(group400, wins, addToCurrentStage: true);
        Assert.Single(addAct);
        Assert.Empty(addPark);

        // Non-destructive overlap avoidance nudges window clear of left strip
        var stripZone = new ScreenRect(0, 34, 216, 980);
        var workArea = new ScreenRect(0, 28, 1920, 1080);
        var nudged = StageGroupCoordinator.ComputeBesideRect(new ScreenRect(50, 100, 850, 700), stripZone, workArea, stripOnRight: false);
        Assert.NotNull(nudged);
        Assert.True(nudged!.Value.Left >= stripZone.Right);
    }

    [Fact]
    public void GlassRenderParams_LiquidVsFrostedPresets_HaveDistinctOptics()
    {
        var liquid = GlassRenderParams.FromPreset(GlassOpacityPreset.Clear, isDarkMode: false, cornerRadiusPx: 20f, isOverlayCard: false);
        var frosted = GlassRenderParams.FromPreset(GlassOpacityPreset.Frosted, isDarkMode: false, cornerRadiusPx: 20f, isOverlayCard: false);

        Assert.True(liquid.Dispersion > frosted.Dispersion);
        Assert.True(liquid.RefractionStrength > frosted.RefractionStrength);
        Assert.True(frosted.BlurRadius > liquid.BlurRadius);
        Assert.True(frosted.TintAlpha > liquid.TintAlpha);
    }

    [Fact]
    public void StageGroupCoordinator_MinimizingForegroundWindow_ImmediatelyShowsInStrip()
    {
        var coord = new StageGroupCoordinator();
        var wechat = new StageWindowEntry(new nint(100), "weixin", "微信", @"C:\WeChat.exe", new ScreenRect(100, 100, 900, 700), IsMinimized: false);
        var browser = new StageWindowEntry(new nint(200), "msedge", "Edge", @"C:\msedge.exe", new ScreenRect(100, 100, 900, 700), IsMinimized: true);

        // WeChat is foreground -> only Edge in strip
        var (vis1, _, _, _) = coord.BuildStrip([wechat, browser], foregroundHwnd: wechat.Hwnd, capacity: 6);
        Assert.Single(vis1);
        Assert.Equal("msedge", vis1[0].Windows[0].AppKey);

        // User minimizes WeChat manually -> WeChat immediately appears in strip alongside Edge!
        var wechatMin = wechat with { IsMinimized = true };
        var (vis2, _, _, _) = coord.BuildStrip([wechatMin, browser], foregroundHwnd: 0, capacity: 6);
        Assert.Equal(2, vis2.Count);
        Assert.Contains(vis2, g => g.Windows.Any(w => w.AppKey == "weixin"));
    }

    [Fact]
    public void GlassSettings_NormalizeMenuBarItemOrder_PreservesCustomOrderAndFillsMissing()
    {
        var custom = new[] { "Clock", "Wifi", "Clock", "UnknownKey", "Tray" };
        var normalized = GlassSettings.NormalizeMenuBarItemOrder(custom);

        Assert.Equal(GlassSettings.DefaultMenuBarItemOrder.Count, normalized.Count);
        Assert.Equal("Clock", normalized[0]);
        Assert.Equal("Wifi", normalized[1]);
        Assert.Equal("Tray", normalized[2]);
        Assert.Contains("ControlCenter", normalized);
        Assert.DoesNotContain("UnknownKey", normalized);
    }

    [Fact]
    public void TaskbarController_DisableTopAppBarReservation_UnregistersWithoutShowingNativeTaskbar()
    {
        var native = new FakeTaskbarNative();
        var ctrl = new TaskbarController(native);
        var mon = new MonitorContext(new nint(1), new ScreenRect(0, 0, 1920, 1080), 1.0, true, new ScreenRect(0, 0, 1920, 1080));

        ctrl.Acquire(new nint(55), mon, 28, reserveTopAppBar: true);
        Assert.Equal(1, native.RegisterCount);
        Assert.False(native.NativeVisible);

        ctrl.SetReserveTopAppBar(false);
        Assert.Equal(1, native.UnregisterCount);
        Assert.False(native.NativeVisible);

        ctrl.SetReserveTopAppBar(true);
        Assert.Equal(2, native.RegisterCount);
        Assert.False(native.NativeVisible);
    }

    private sealed class FakeTaskbarNative : ITaskbarNative
    {
        public bool NativeVisible { get; private set; } = true;
        public int RegisterCount { get; private set; }
        public int UnregisterCount { get; private set; }

        public nint FindPrimaryTaskbar() => new(999);
        public bool SetWindowVisible(nint hwnd, bool visible) { NativeVisible = visible; return true; }
        public bool RegisterTopAppBar(nint appBarHwnd, int heightPx, ScreenRect monitorBounds) { RegisterCount++; return true; }
        public void UnregisterAppBar(nint appBarHwnd) => UnregisterCount++;
        public bool IsD3DFullscreenActive() => false;
    }
}
