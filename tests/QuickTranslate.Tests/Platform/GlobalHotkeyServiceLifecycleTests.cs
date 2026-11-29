using System.Windows.Threading;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Platform.Hotkeys;
using QuickTranslate.Platform.Win32;
using Xunit;

namespace QuickTranslate.Tests.Platform;

public class GlobalHotkeyServiceLifecycleTests
{
    [Fact]
    public void Dispose_ReleasesNativeResources_AndIsIdempotent()
    {
        RunOnSta(() =>
        {
            var service = new GlobalHotkeyService();
            service.Dispose();
            service.Dispose();
            Assert.Throws<ObjectDisposedException>(() =>
                service.Register(1, HotkeyModifiers.Alt, KeyboardKey.D1));
        });
    }

    [Fact]
    public void BlockSideButton_PublishesSingleDownAndUp_EvenAfterModifierRelease()
    {
        RunOnSta(() =>
        {
            using var service = new GlobalHotkeyService();
            Assert.True(service.Register(DefaultHotkeyBroker.WordId, HotkeyModifiers.None, KeyboardKey.XButton1));
            Assert.True(service.Register(DefaultHotkeyBroker.BlockId, HotkeyModifiers.Ctrl, KeyboardKey.XButton1));
            var states = new List<KeyStateChangedEventArgs>();
            var presses = new List<HotkeyEventArgs>();
            service.KeyStateChanged += (_, args) => states.Add(args);
            service.HotkeyPressed += (_, args) => presses.Add(args);

            service.ProcessMouseButton(KeyboardKey.XButton1, true, new PhysicalPoint(20, 30), HotkeyModifiers.Ctrl);
            var releasePoint = new PhysicalPoint(-30, 35);
            service.ProcessMouseButton(KeyboardKey.XButton1, false, releasePoint, HotkeyModifiers.None);
            Assert.Empty(states);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

            Assert.Collection(states,
                down => Assert.Equal(KeyStatePhase.Down, down.Phase),
                up => Assert.Equal(KeyStatePhase.Up, up.Phase));
            Assert.All(states, args => Assert.Equal(DefaultHotkeyBroker.BlockId, args.Id));
            Assert.Null(states[0].ReleasePoint);
            Assert.Equal(releasePoint, states[1].ReleasePoint);
            Assert.Empty(presses);
        });
    }

    [Fact]
    public void PointerObserver_ReceivesPhysicalButtonDownWithoutMouseHotkey()
    {
        RunOnSta(() =>
        {
            using var service = new GlobalHotkeyService();
            var presses = new List<PhysicalPoint>();
            service.PointerPressed += presses.Add;
            var point = new PhysicalPoint(-140, 480);

            service.ProcessMouseButton(KeyboardKey.LButton, true, point, HotkeyModifiers.None);
            service.ProcessMouseButton(KeyboardKey.LButton, false, point, HotkeyModifiers.None);
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Background);

            Assert.Equal(point, Assert.Single(presses));
        });
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)), "Hotkey test did not finish.");
        Assert.Null(failure);
    }
}
