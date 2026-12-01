using QuickTranslate.Core.Common;
using QuickTranslate.Core.Options;

namespace QuickTranslate.Core.Abstractions;

public interface IHotkeyBroker
{
    HotkeyRegistration Registration { get; }
    void RegisterDefaultsFromSettings(AppSettings settings);
    Result TryUpdateHotkeys(HotkeyCombo newWord, HotkeyCombo newBlock);
    bool Probe(HotkeyModifiers mods, KeyboardKey key);
    event EventHandler<HotkeyEvent>? HotkeyFired;
    event EventHandler<HotkeyHoldEventArgs>? BlockHoldStateChanged;
    void UnregisterAll();
}

public readonly record struct HotkeyBinding(HotkeyModifiers Modifiers, KeyboardKey Key);

/// <summary>The bindings currently registered for the two configurable hotkey slots.</summary>
public sealed record HotkeyRegistration(HotkeyBinding? Word, HotkeyBinding? Block);
