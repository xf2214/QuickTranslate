using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Windows.Interop;
using Microsoft.Extensions.Logging;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Platform.UnmanagedMethods;
using QuickTranslate.Platform.Hotkeys;

namespace QuickTranslate.Platform.Win32;

public sealed class GlobalHotkeyService : IGlobalHotkeyService, IPointerPressSource, IDisposable
{
    private const int MessageHandled = 0;
    private const int HC_ACTION = 0;

    private readonly HwndSource _source;
    private readonly ILogger<GlobalHotkeyService>? _logger;
    private readonly Dictionary<int, (HotkeyModifiers Modifiers, KeyboardKey Key)> _registered = new();
    private bool _disposed;

    // 鼠标按钮热键：RegisterHotKey 不支持鼠标按键（VK 0x01-0x06），需用低级鼠标钩子
    private readonly Dictionary<int, (HotkeyModifiers Modifiers, KeyboardKey Key)> _mouseButtonHotkeys = new();
    private IntPtr _mouseHookHandle = IntPtr.Zero;
    private User32.LowLevelMouseProc? _mouseHookProc;
    private Action<PhysicalPoint>? _pointerPressed;

    // 键盘长按检测：WH_KEYBOARD_LL 钩子
    private IntPtr _keyboardHookHandle = IntPtr.Zero;
    private User32.LowLevelKeyboardProc? _keyboardHookProc;
    private readonly Dictionary<int, DateTime> _downTimes = new();
    private readonly EscapeKeyState _escapeKeyState = new();

    public event EventHandler<HotkeyEventArgs>? HotkeyPressed;
    public event EventHandler<KeyStateChangedEventArgs>? KeyStateChanged;

    public event Action<PhysicalPoint> PointerPressed
    {
        add
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pointerPressed += value;
            EnsureMouseHookInstalled();
        }
        remove
        {
            _pointerPressed -= value;
            ReleaseMouseHookIfUnused();
        }
    }

    public GlobalHotkeyService(ILogger<GlobalHotkeyService>? logger = null)
    {
        _logger = logger;
        var parameters = new HwndSourceParameters("QuickTranslate.GlobalHotkeyWindow")
        {
            ParentWindow = IntPtr.Zero,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            HwndSourceHook = WndProc,
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0
        };

        _source = new HwndSource(parameters);
        try
        {
            // Escape must work even when both configured hotkeys are mouse buttons.
            EnsureKeyboardHookInstalled();
        }
        catch
        {
            _source.Dispose();
            throw;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == User32.WM_HOTKEY)
        {
            int id = (int)wParam.ToInt64();
            uint modifiers = (uint)(lParam.ToInt64() & 0xFFFF);
            int vk = (int)((lParam.ToInt64() >> 16) & 0xFFFF);

            // RegisterHotKey still reserves the combination. Block is dispatched
            // from its physical down/up pair so one press cannot fire twice.
            if (id != DefaultHotkeyBroker.BlockId && _registered.ContainsKey(id))
            {
                HotkeyModifiers mods = HotkeyModifiers.None;
                if ((modifiers & User32.MOD_ALT) != 0) mods |= HotkeyModifiers.Alt;
                if ((modifiers & User32.MOD_CONTROL) != 0) mods |= HotkeyModifiers.Ctrl;
                if ((modifiers & User32.MOD_SHIFT) != 0) mods |= HotkeyModifiers.Shift;
                if ((modifiers & User32.MOD_WIN) != 0) mods |= HotkeyModifiers.Win;

                // 按键合法性判断：任何情况下都不得抛异常。曾有构建把 vk 误当 uint，
                // 导致 Enum.IsDefined 抛 ArgumentException，热键在派发前就被中断（按了没反应）。
                KeyboardKey key = KeyboardKey.None;
                try
                {
                    key = vk >= 0 && Enum.IsDefined(typeof(KeyboardKey), vk)
                        ? (KeyboardKey)vk
                        : KeyboardKey.None;
                }
                catch (ArgumentException)
                {
                    key = KeyboardKey.None;
                }

                var args = new HotkeyEventArgs(id, mods, key);

                _ = _source.Dispatcher.BeginInvoke(() => HotkeyPressed?.Invoke(this, args));
            }

            handled = true;
            return (IntPtr)MessageHandled;
        }

        return IntPtr.Zero;
    }

    public bool Register(int id, HotkeyModifiers modifiers, KeyboardKey key)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // 鼠标按键走低级鼠标钩子，RegisterHotKey 不支持
        if (IsMouseButton(key))
        {
            return RegisterMouseButtonHotkey(id, modifiers, key);
        }

        uint fsModifiers = 0;
        if (modifiers.HasFlag(HotkeyModifiers.Alt)) fsModifiers |= User32.MOD_ALT;
        if (modifiers.HasFlag(HotkeyModifiers.Ctrl)) fsModifiers |= User32.MOD_CONTROL;
        if (modifiers.HasFlag(HotkeyModifiers.Shift)) fsModifiers |= User32.MOD_SHIFT;
        if (modifiers.HasFlag(HotkeyModifiers.Win)) fsModifiers |= User32.MOD_WIN;
        fsModifiers |= User32.MOD_NOREPEAT;

        uint vk = (uint)key;

        if (_registered.ContainsKey(id))
        {
            User32.UnregisterHotKey(_source.Handle, id);
            _registered.Remove(id);
        }

        bool ok = User32.RegisterHotKey(_source.Handle, id, fsModifiers, vk);
        if (ok)
        {
            _registered[id] = (modifiers, key);
            _mouseButtonHotkeys.Remove(id);
            _downTimes.Remove(id);
            ReleaseMouseHookIfUnused();
            EnsureKeyboardHookInstalled();
        }

        return ok;
    }

    private bool RegisterMouseButtonHotkey(int id, HotkeyModifiers modifiers, KeyboardKey key)
    {
        if (_mouseButtonHotkeys.Any(pair => pair.Key != id && pair.Value == (modifiers, key)) ||
            !EnsureMouseHookInstalled())
            return false;

        if (_registered.Remove(id))
            User32.UnregisterHotKey(_source.Handle, id);
        _downTimes.Remove(id);
        _mouseButtonHotkeys[id] = (modifiers, key);
        return true;
    }

    private bool EnsureMouseHookInstalled()
    {
        if (_mouseHookHandle != IntPtr.Zero)
            return true;

        _mouseHookProc = MouseHookCallback;
        IntPtr hMod = Kernel32.GetModuleHandleW(null);
        _mouseHookHandle = User32.SetWindowsHookExW(User32.WH_MOUSE_LL, _mouseHookProc, hMod, 0);
        if (_mouseHookHandle == IntPtr.Zero)
        {
            _mouseHookProc = null;
            _logger?.LogWarning("Unable to install mouse hook, Win32={ErrorCode}", Marshal.GetLastWin32Error());
        }
        return _mouseHookHandle != IntPtr.Zero;
    }

    private void EnsureKeyboardHookInstalled()
    {
        if (_keyboardHookHandle != IntPtr.Zero)
            return;

        _keyboardHookProc = KeyboardHookCallback;
        IntPtr hMod = Kernel32.GetModuleHandleW(null);
        _keyboardHookHandle = User32.SetWindowsHookExW(User32.WH_KEYBOARD_LL, _keyboardHookProc, hMod, 0);
        if (_keyboardHookHandle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Unable to install keyboard hook [ErrorCode=HOTKEY_KEYBOARD_HOOK_FAIL]");
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && _escapeKeyState.ShouldEmit(nCode, (int)wParam, Marshal.ReadInt32(lParam)))
        {
            var args = new HotkeyEventArgs(DefaultHotkeyBroker.EscId, HotkeyModifiers.None, KeyboardKey.Escape);
            // Keep native hook callbacks short and pass Escape through to the foreground app.
            _source.Dispatcher.BeginInvoke(() => HotkeyPressed?.Invoke(this, args));
        }

        if (nCode == HC_ACTION && _registered.Count > 0)
        {
            int msg = (int)wParam.ToInt64();
            bool isDown = msg == User32.WM_KEYDOWN || msg == User32.WM_SYSKEYDOWN;
            bool isUp = msg == User32.WM_KEYUP || msg == User32.WM_SYSKEYUP;
            if (isDown || isUp)
            {
                int vk = Marshal.ReadInt32(lParam);
                foreach (var kvp in _registered.ToArray())
                {
                    int id = kvp.Key;
                    var (mods, key) = kvp.Value;
                    if ((int)key != vk)
                        continue;

                    if (!isDown || ReadModifiers() == mods)
                        TrackKeyState(id, isDown);
                }
            }
        }

        return User32.CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private void RaiseKeyStateChanged(KeyStateChangedEventArgs args)
    {
        // Use the same ordered dispatcher queue as Escape. Native hooks never
        // wait for OCR cancellation, layout, or popup updates.
        _ = _source.Dispatcher.BeginInvoke(() => KeyStateChanged?.Invoke(this, args));
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == HC_ACTION)
        {
            int msg = (int)wParam;
            var key = msg switch
            {
                User32.WM_LBUTTONDOWN or User32.WM_LBUTTONUP => KeyboardKey.LButton,
                User32.WM_RBUTTONDOWN or User32.WM_RBUTTONUP => KeyboardKey.RButton,
                User32.WM_MBUTTONDOWN or User32.WM_MBUTTONUP => KeyboardKey.MButton,
                User32.WM_XBUTTONDOWN or User32.WM_XBUTTONUP => (Marshal.ReadInt32(lParam, 8) >> 16) == User32.XBUTTON1
                    ? KeyboardKey.XButton1
                    : KeyboardKey.XButton2,
                _ => KeyboardKey.None
            };
            if (key != KeyboardKey.None)
            {
                bool isDown = msg is User32.WM_XBUTTONDOWN or User32.WM_LBUTTONDOWN or User32.WM_RBUTTONDOWN or User32.WM_MBUTTONDOWN;
                var point = new PhysicalPoint(Marshal.ReadInt32(lParam), Marshal.ReadInt32(lParam, 4));
                ProcessMouseButton(key, isDown, point, ReadModifiers());
            }
        }

        return User32.CallNextHookEx(_mouseHookHandle, nCode, wParam, lParam);
    }

    internal void ProcessMouseButton(KeyboardKey button, bool isDown, PhysicalPoint point, HotkeyModifiers modifiers)
    {
        if (isDown && _pointerPressed is { } observers)
            _ = _source.Dispatcher.BeginInvoke(() => observers(point));

        foreach (var (id, combo) in _mouseButtonHotkeys.ToArray())
        {
            if (combo.Key != button || (isDown && combo.Modifiers != modifiers))
                continue;

            if (id == DefaultHotkeyBroker.BlockId)
            {
                TrackKeyState(id, isDown, point);
            }
            else if (isDown)
            {
                var args = new HotkeyEventArgs(id, combo.Modifiers, button);
                _ = _source.Dispatcher.BeginInvoke(() => HotkeyPressed?.Invoke(this, args));
            }
        }
    }

    private void TrackKeyState(int id, bool isDown, PhysicalPoint? mousePoint = null)
    {
        var timestamp = DateTimeOffset.UtcNow;
        if (isDown)
        {
            if (_downTimes.TryAdd(id, timestamp.UtcDateTime))
                RaiseKeyStateChanged(new KeyStateChangedEventArgs(id, KeyStatePhase.Down, null, timestamp));
        }
        // Release may arrive after a modifier has already been released.
        else if (_downTimes.Remove(id, out var downTime))
        {
            // Capture before posting. The cursor may move before the dispatcher handles the release.
            var releasePoint = id == DefaultHotkeyBroker.BlockId ? mousePoint ?? ReadReleasePoint() : null;
            RaiseKeyStateChanged(new KeyStateChangedEventArgs(id, KeyStatePhase.Up, timestamp.UtcDateTime - downTime, timestamp)
                { ReleasePoint = releasePoint });
        }
    }

    private static unsafe PhysicalPoint? ReadReleasePoint()
    {
        POINT point;
        return User32.GetCursorPos(&point) ? new PhysicalPoint(point.X, point.Y) : null;
    }

    private static HotkeyModifiers ReadModifiers()
    {
        static bool IsDown(int key) => (User32.GetAsyncKeyState(key) & 0x8000) != 0;

        var modifiers = HotkeyModifiers.None;
        if (IsDown(0x12)) modifiers |= HotkeyModifiers.Alt;
        if (IsDown(0x11)) modifiers |= HotkeyModifiers.Ctrl;
        if (IsDown(0x10)) modifiers |= HotkeyModifiers.Shift;
        if (IsDown(0x5B) || IsDown(0x5C)) modifiers |= HotkeyModifiers.Win;
        return modifiers;
    }

    private static bool IsMouseButton(KeyboardKey key)
    {
        return key == KeyboardKey.LButton ||
               key == KeyboardKey.RButton ||
               key == KeyboardKey.MButton ||
               key == KeyboardKey.XButton1 ||
               key == KeyboardKey.XButton2;
    }

    public void Unregister(int id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_registered.Remove(id))
        {
            User32.UnregisterHotKey(_source.Handle, id);
        }

        _mouseButtonHotkeys.Remove(id);
        _downTimes.Remove(id);

        ReleaseMouseHookIfUnused();

        // Keep the keyboard hook alive for Escape, including mouse-only configurations.
    }

    public void UnregisterAll()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ClearRegistrations();
    }

    private void ClearRegistrations()
    {
        foreach (int id in _registered.Keys)
        {
            User32.UnregisterHotKey(_source.Handle, id);
        }
        _registered.Clear();
        _mouseButtonHotkeys.Clear();
        _downTimes.Clear();

        ReleaseMouseHookIfUnused();
    }

    private void ReleaseMouseHookIfUnused()
    {
        if (_mouseHookHandle == IntPtr.Zero || _mouseButtonHotkeys.Count != 0 || _pointerPressed != null)
            return;

        User32.UnhookWindowsHookEx(_mouseHookHandle);
        _mouseHookHandle = IntPtr.Zero;
        _mouseHookProc = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _pointerPressed = null;
        ClearRegistrations();
        if (_keyboardHookHandle != IntPtr.Zero)
        {
            User32.UnhookWindowsHookEx(_keyboardHookHandle);
            _keyboardHookHandle = IntPtr.Zero;
            _keyboardHookProc = null;
        }
        _escapeKeyState.Reset();
        _source.Dispose();
        _disposed = true;
    }
}
