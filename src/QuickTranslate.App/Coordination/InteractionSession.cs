using System.Windows.Threading;

namespace QuickTranslate.App.Coordination;

/// <summary>Serializes ownership changes and commits to the shared interaction UI.</summary>
public sealed class InteractionSession
{
    private readonly object _headlessGate = new();
    private object? _owner;
    private Action? _cancel;

    internal void Begin(object owner, Action cancel, Action start) => Run(() =>
    {
        var previous = _cancel;
        _owner = owner;
        _cancel = cancel;
        previous?.Invoke();
        start();
    });

    internal void Cancel(object owner, Action clear) => Run(() =>
    {
        if (_owner is not null && !ReferenceEquals(_owner, owner)) return;
        _owner = null;
        _cancel = null;
        clear();
    });

    internal void Run(Action action)
    {
        Dispatcher? dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            lock (_headlessGate) action();
        }
        else if (dispatcher.CheckAccess())
        {
            action();
        }
        else if (!dispatcher.HasShutdownStarted)
        {
            dispatcher.Invoke(action, DispatcherPriority.Normal);
        }
    }
}
