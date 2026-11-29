using Microsoft.Extensions.Logging.Abstractions;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Platform.Hotkeys;
using Xunit;

namespace QuickTranslate.Tests.Platform;

public class HotkeyBrokerHoldTests
{
    [Fact]
    public void Block_DisablingDragInLiveSettingsRestoresTap()
    {
        var service = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(service, new FakeAppLifecycle(), NullLogger<DefaultHotkeyBroker>.Instance);
        var settings = new AppSettings { EnableDragSelection = true };
        broker.RegisterDefaultsFromSettings(settings);
        settings.EnableDragSelection = false;
        var taps = new List<HotkeyEventType>();
        broker.HotkeyFired += (_, e) => taps.Add(e.Type);

        service.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        service.RaiseKeyUp(DefaultHotkeyBroker.BlockId);

        Assert.Equal(HotkeyEventType.Block, Assert.Single(taps));
    }

    [Fact]
    public void Block_HoldEnd_ForwardsPhysicalReleasePoint()
    {
        var service = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(service, new FakeAppLifecycle(),
            NullLogger<DefaultHotkeyBroker>.Instance) { EnableDragSelection = true };
        PhysicalPoint? delivered = null;
        broker.BlockHoldStateChanged += (_, e) =>
        {
            if (e.Phase == HotkeyHoldPhase.End) delivered = e.ReleasePoint;
        };

        var releasedAt = new PhysicalPoint(-50, 75);
        service.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        service.RaiseKeyUp(DefaultHotkeyBroker.BlockId, releasedAt);

        Assert.Equal(releasedAt, delivered);
    }

    [Fact]
    public void Block_TwoPhysicalTaps_BothFire()
    {
        var service = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(service, new FakeAppLifecycle(),
            NullLogger<DefaultHotkeyBroker>.Instance);
        int taps = 0;
        broker.HotkeyFired += (_, e) => { if (e.Type == HotkeyEventType.Block) taps++; };

        service.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        service.RaiseKeyUp(DefaultHotkeyBroker.BlockId);
        service.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        service.RaiseKeyUp(DefaultHotkeyBroker.BlockId);

        Assert.Equal(2, taps);
    }

    [Fact]
    public async Task Block_HoldOver400ms_FiresHoldStartThenHoldEnd()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger);
        int holdStarts = 0, holdEnds = 0, fires = 0;
        broker.BlockHoldStateChanged += (s, e) => { if (e.Phase == HotkeyHoldPhase.Start) holdStarts++; if (e.Phase == HotkeyHoldPhase.End) holdEnds++; };
        broker.HotkeyFired += (s, e) => fires++;

        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(450);
        svc.RaiseKeyUp(DefaultHotkeyBroker.BlockId);
        await Task.Delay(80);

        Assert.Equal(1, holdStarts);
        Assert.Equal(1, holdEnds);
        Assert.Equal(0, fires);
    }

    [Fact]
    public async Task Block_TapUnder400ms_FiresHotkeyFiredOnly()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger);
        int holdStarts = 0, holdEnds = 0, fires = 0;
        HotkeyEvent? firedEvent = null;
        broker.BlockHoldStateChanged += (s, e) => { if (e.Phase == HotkeyHoldPhase.Start) holdStarts++; if (e.Phase == HotkeyHoldPhase.End) holdEnds++; };
        broker.HotkeyFired += (s, e) => { fires++; firedEvent = e; };

        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(200);
        svc.RaiseKeyUp(DefaultHotkeyBroker.BlockId);
        await Task.Delay(80);

        Assert.Equal(0, holdStarts);
        Assert.Equal(0, holdEnds);
        Assert.Equal(1, fires);
        Assert.NotNull(firedEvent);
        Assert.Equal(HotkeyEventType.Block, firedEvent!.Value.Type);
    }

    [Fact]
    public async Task Block_HoldEndDuration_IsAtLeast400ms()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger);
        TimeSpan? endDuration = null;
        broker.BlockHoldStateChanged += (s, e) => { if (e.Phase == HotkeyHoldPhase.End) endDuration = e.HoldDuration; };

        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(450);
        svc.RaiseKeyUp(DefaultHotkeyBroker.BlockId);
        await Task.Delay(80);

        Assert.NotNull(endDuration);
        Assert.True(endDuration!.Value.TotalMilliseconds >= 400, $"HoldDuration {endDuration.Value.TotalMilliseconds} should be >=400ms");
        Assert.True(endDuration!.Value.TotalMilliseconds < 2000, $"HoldDuration {endDuration.Value.TotalMilliseconds} should be <2000ms");
    }

    [Fact]
    public async Task Block_Hold_DoesNotFireViaWmHotkeyDuplicate()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger);
        int fires = 0;
        broker.HotkeyFired += (s, e) => fires++;
        // Simulate WM_HOTKEY arriving during hold (should be suppressed)
        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(50);
        svc.RaiseHotkeyPressed(DefaultHotkeyBroker.BlockId);
        await Task.Delay(400);
        svc.RaiseKeyUp(DefaultHotkeyBroker.BlockId);
        await Task.Delay(80);
        // Should have 0 fires because hold path owns Block
        Assert.Equal(0, fires);
    }

    [Fact]
    public async Task Block_DragSelectionEnabled_KeyDownImmediatelyFiresHoldStart()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger) { EnableDragSelection = true };
        int holdStarts = 0;
        broker.BlockHoldStateChanged += (s, e) => { if (e.Phase == HotkeyHoldPhase.Start) holdStarts++; };

        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(50); // Instant hold delivery, does not need 400ms

        Assert.Equal(1, holdStarts);
    }

    [Fact]
    public async Task Block_DragSelectionEnabled_ShortTap_FiresHoldStartAndEnd_NoHotkeyFired()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger) { EnableDragSelection = true };
        int holdStarts = 0, holdEnds = 0, fires = 0;
        broker.BlockHoldStateChanged += (s, e) => { if (e.Phase == HotkeyHoldPhase.Start) holdStarts++; if (e.Phase == HotkeyHoldPhase.End) holdEnds++; };
        broker.HotkeyFired += (s, e) => fires++;

        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(30);
        svc.RaiseKeyUp(DefaultHotkeyBroker.BlockId);
        await Task.Delay(50);

        Assert.Equal(1, holdStarts);
        Assert.Equal(1, holdEnds);
        Assert.Equal(0, fires);
    }

    [Fact]
    public async Task Block_DragSelectionEnabled_DelayedWmHotkey_IsSuppressed()
    {
        var svc = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        var logger = NullLogger<DefaultHotkeyBroker>.Instance;
        var broker = new DefaultHotkeyBroker(svc, lifecycle, logger) { EnableDragSelection = true };
        int fires = 0;
        broker.HotkeyFired += (s, e) => fires++;

        // Press down then up
        svc.RaiseKeyDown(DefaultHotkeyBroker.BlockId);
        await Task.Delay(20);
        svc.RaiseKeyUp(DefaultHotkeyBroker.BlockId);

        // Delayed WM_HOTKEY arrives after release
        svc.RaiseHotkeyPressed(DefaultHotkeyBroker.BlockId);
        await Task.Delay(50);

        Assert.Equal(0, fires);
    }
}
