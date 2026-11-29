using Microsoft.Extensions.Logging;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Common;
using QuickTranslate.Core.Options;

namespace QuickTranslate.Platform.Hotkeys;

public class DefaultHotkeyBroker : IHotkeyBroker, IDisposable
{
    public const int WordId = 0xB001;
    public const int BlockId = 0xB002;
    public const int EscId = 0xB003;

    private readonly IGlobalHotkeyService _globalHotkeyService;
    private readonly IAppLifecycle _appLifecycle;
    private readonly ILogger<DefaultHotkeyBroker> _logger;
    private readonly IEscHook? _escHook;
    private readonly SynchronizationContext? _eventContext;

    private HotkeyCombo? _wordCombo;
    private HotkeyCombo? _blockCombo;
    private HotkeyCombo? _escCombo;
    private AppSettings? _registeredSettings;
    private bool? _dragSelectionOverride;
    public bool EnableDragSelection
    {
        get => _dragSelectionOverride ?? _registeredSettings?.EnableDragSelection ?? false;
        set => _dragSelectionOverride = value;
    }

    private const int HoldThresholdMs = 400;
    private CancellationTokenSource? _holdCts;
    private DateTimeOffset? _blockDownTimestamp;
    private bool _holdStarted;
    private readonly object _holdLock = new();
    private bool _disposed;

    public event EventHandler<HotkeyEvent>? HotkeyFired;
    public event EventHandler<HotkeyHoldEventArgs>? BlockHoldStateChanged;

    public DefaultHotkeyBroker(
        IGlobalHotkeyService globalHotkeyService,
        IAppLifecycle appLifecycle,
        ILogger<DefaultHotkeyBroker> logger,
        IEscHook? escHook = null)
    {
        _globalHotkeyService = globalHotkeyService;
        _appLifecycle = appLifecycle;
        _logger = logger;
        _escHook = escHook;
        _eventContext = SynchronizationContext.Current;

        _globalHotkeyService.HotkeyPressed += OnGlobalHotkeyPressed;
        _globalHotkeyService.KeyStateChanged += OnKeyStateChanged;
    }

    public void RegisterDefaultsFromSettings(AppSettings settings)
    {
        _registeredSettings = settings;
        _dragSelectionOverride = null;
        UnregisterAll();

        if (!Register(WordId, settings.WordHotkey))
        {
            _logger.LogWarning("Failed to register Word hotkey: {Combo}", settings.WordHotkey);
        }
        else
        {
            _wordCombo = settings.WordHotkey;
        }

        if (!Register(BlockId, settings.BlockHotkey))
        {
            _logger.LogWarning("Failed to register Block hotkey: {Combo}", settings.BlockHotkey);
        }
        else
        {
            _blockCombo = settings.BlockHotkey;
        }

        // 注意：Escape 键不能通过 RegisterHotKey 无修饰符注册（Win32 API 系统直接拒绝）。
        // 取消操作由 IEscHook（低级键盘钩子）独立触发，这里不再尝试注册 Esc 全局热键。
        _escCombo = null;
    }

    public Result TryUpdateHotkeys(HotkeyCombo newWord, HotkeyCombo newBlock)
    {
        var oldWord = _wordCombo;
        var oldBlock = _blockCombo;

        bool changeWord = !Matches(oldWord, newWord);
        bool changeBlock = !Matches(oldBlock, newBlock);
        if (!changeWord && !changeBlock) return Result.Ok();

        // Release only changed bindings, but release both first if the user is swapping keys.
        if (changeWord) _globalHotkeyService.Unregister(WordId);
        if (changeBlock)
        {
            ResetBlockHold();
            _globalHotkeyService.Unregister(BlockId);
        }
        string? error = null;
        if (changeWord && !Register(WordId, newWord))
            error = $"Word hotkey conflict: {newWord.Modifiers}+{newWord.Key}";
        else if (changeBlock && !Register(BlockId, newBlock))
            error = $"Block hotkey conflict: {newBlock.Modifiers}+{newBlock.Key}";
        if (error == null)
        {
            _wordCombo = newWord;
            _blockCombo = newBlock;
            return Result.Ok();
        }

        if (changeWord) _globalHotkeyService.Unregister(WordId);
        if (changeBlock) _globalHotkeyService.Unregister(BlockId);
        if (changeWord) _wordCombo = RestoreBinding(WordId, oldWord);
        if (changeBlock) _blockCombo = RestoreBinding(BlockId, oldBlock);
        if ((oldWord != null && _wordCombo == null) || (oldBlock != null && _blockCombo == null))
            error += "；部分原快捷键已无法恢复，请重新选择。";
        return Result.Fail(error);
    }

    private static bool Matches(HotkeyCombo? current, HotkeyCombo requested) =>
        current != null && current.Modifiers == requested.Modifiers && current.Key == requested.Key;

    private HotkeyCombo? RestoreBinding(int id, HotkeyCombo? old)
    {
        if (old == null || Register(id, old)) return old;
        _logger.LogWarning("Failed to restore hotkey {Id} [ErrorCode=HOTKEY_ROLLBACK_FAIL]", id);
        return null;
    }

    public void UnregisterAll()
    {
        try { _globalHotkeyService.Unregister(WordId); } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.UnregisterAll] Unregister WordId {Id} failed [ErrorCode=HOTKEY_UNREGISTER_FAIL]", WordId); }
        try { _globalHotkeyService.Unregister(BlockId); } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.UnregisterAll] Unregister BlockId {Id} failed [ErrorCode=HOTKEY_UNREGISTER_FAIL]", BlockId); }
        try { _globalHotkeyService.Unregister(EscId); } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.UnregisterAll] Unregister EscId {Id} failed [ErrorCode=HOTKEY_UNREGISTER_FAIL]", EscId); }
        _wordCombo = null;
        _blockCombo = null;
        ResetBlockHold();
    }

    private void ResetBlockHold()
    {
        lock (_holdLock)
        {
            try { _holdCts?.Cancel(); } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.UnregisterAll] Hold CTS cancel failed [ErrorCode=HOTKEY_CANCEL_FAIL]"); }
            _holdCts?.Dispose();
            _holdCts = null;
            _blockDownTimestamp = null;
            _holdStarted = false;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _globalHotkeyService.HotkeyPressed -= OnGlobalHotkeyPressed; } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.Dispose] HotkeyPressed unsubscribe failed [ErrorCode=HOTKEY_UNSUBSCRIBE_FAIL]"); }
        try { _globalHotkeyService.KeyStateChanged -= OnKeyStateChanged; } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.Dispose] KeyStateChanged unsubscribe failed [ErrorCode=HOTKEY_UNSUBSCRIBE_FAIL]"); }
        UnregisterAll();
        GC.SuppressFinalize(this);
    }

    public bool Probe(HotkeyModifiers mods, KeyboardKey key)
    {
        const int probeId = 0xBFFF;
        try
        {
            // 自身已注册的组合不视为冲突（Win32 RegisterHotKey 同句柄下同组合+异ID必失败）
            if (_wordCombo != null &&
                _wordCombo.Modifiers == mods &&
                _wordCombo.Key == key)
            {
                return true;
            }
            if (_blockCombo != null &&
                _blockCombo.Modifiers == mods &&
                _blockCombo.Key == key)
            {
                return true;
            }
            if (_escCombo != null &&
                _escCombo.Modifiers == mods &&
                _escCombo.Key == key)
            {
                return true;
            }

            bool ok = _globalHotkeyService.Register(probeId, mods, key);
            if (ok)
            {
                _globalHotkeyService.Unregister(probeId);
            }
            return ok;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "[HotkeyBroker.Probe] Probe failed for {Mods}+{Key} [ErrorCode=HOTKEY_PROBE_FAIL]", mods, key);
            return false;
        }
    }

    private bool Register(int id, HotkeyCombo c)
    {
        try { return _globalHotkeyService.Register(id, c.Modifiers, c.Key); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to register hotkey {Id} [ErrorCode=HOTKEY_REGISTER_FAIL]", id);
            return false;
        }
    }

    private void OnGlobalHotkeyPressed(object? sender, HotkeyEventArgs e)
    {
        HotkeyEventType? eventType = null;

        switch (e.Id)
        {
            case WordId:
                if (_appLifecycle.IsPaused)
                {
                    _logger.LogDebug("hotkey suppressed by paused");
                    return;
                }
                ResetBlockHold();
                eventType = HotkeyEventType.Word;
                break;
            case BlockId:
                if (_appLifecycle.IsPaused)
                {
                    _logger.LogDebug("hotkey suppressed by paused");
                    return;
                }
                if (EnableDragSelection)
                {
                    _logger.LogDebug("Block WM_HOTKEY suppressed because drag selection is enabled");
                    return;
                }
                lock (_holdLock)
                {
                    if (_blockDownTimestamp != null || _holdCts != null || _holdStarted)
                    {
                        _logger.LogDebug("Block WM_HOTKEY suppressed by hold tracking");
                        return;
                    }
                }
                eventType = HotkeyEventType.Block;
                break;
            case EscId:
                // A canceled press must not restart the block pipeline on timer expiry/key-up.
                ResetBlockHold();
                eventType = HotkeyEventType.Escape;
                break;
        }

        if (!eventType.HasValue)
            return;

        var hotkeyEvent = new HotkeyEvent(eventType.Value, DateTimeOffset.Now);
        HotkeyFired?.Invoke(this, hotkeyEvent);

        if (eventType.Value == HotkeyEventType.Escape)
        {
            _escHook?.RaiseEscPressed();
        }
    }

    private void OnKeyStateChanged(object? sender, KeyStateChangedEventArgs e)
    {
        if (e.Id != BlockId)
            return;

        if (e.Phase == KeyStatePhase.Down)
        {
            HandleBlockDown(e);
        }
        else if (e.Phase == KeyStatePhase.Up)
        {
            HandleBlockUp(e);
        }
    }

    private void HandleBlockDown(KeyStateChangedEventArgs e)
    {
        if (_appLifecycle.IsPaused)
        {
            _logger.LogDebug("Block hold down suppressed by paused");
            return;
        }

        if (EnableDragSelection)
        {
            lock (_holdLock)
            {
                if (_blockDownTimestamp != null && _holdStarted)
                    return;
                _blockDownTimestamp = e.Timestamp;
                _holdStarted = true;
                _holdCts?.Cancel();
                _holdCts?.Dispose();
                _holdCts = null;
            }

            var holdArgs = new HotkeyHoldEventArgs(HotkeyEventType.Block, HotkeyHoldPhase.Start, TimeSpan.Zero, DateTimeOffset.Now, BlockId);
            BlockHoldStateChanged?.Invoke(this, holdArgs);
            _logger.LogDebug("Block drag selection hold started immediately (0ms)");
            return;
        }

        CancellationTokenSource cts;
        CancellationToken holdToken;
        lock (_holdLock)
        {
            if (_blockDownTimestamp != null && _holdCts != null)
                return;
            _blockDownTimestamp = e.Timestamp;
            _holdStarted = false;
            _holdCts?.Cancel();
            _holdCts?.Dispose();
            _holdCts = new CancellationTokenSource();
            cts = _holdCts;
            holdToken = cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(HoldThresholdMs, holdToken).ConfigureAwait(false);
            }
            catch (TaskCanceledException)
            {
                return;
            }

            void DeliverHoldStart()
            {
                lock (_holdLock)
                {
                    if (!ReferenceEquals(_holdCts, cts) || holdToken.IsCancellationRequested || _disposed || _holdStarted) return;
                    _holdStarted = true;
                    var holdArgs = new HotkeyHoldEventArgs(HotkeyEventType.Block, HotkeyHoldPhase.Start, TimeSpan.FromMilliseconds(HoldThresholdMs), DateTimeOffset.Now, BlockId);
                    BlockHoldStateChanged?.Invoke(this, holdArgs);
                    _logger.LogDebug("Block hold started after {Threshold}ms", HoldThresholdMs);
                }
            }

            // WPF delivers Escape on the owning context too: cancellation and HoldStart
            // cannot overtake each other. Recheck the token when a queued start is delivered.
            if (_eventContext != null)
                _eventContext.Post(_ => DeliverHoldStart(), null);
            else
                DeliverHoldStart();
        }).ContinueWith(t =>
        {
            // Delay 取消已在内部处理；这里只兜订阅者回调等意外异常，避免 UnobservedTaskException
            try { _logger.LogDebug(t.Exception, "[HotkeyBroker] Block hold fire faulted (non-fatal)"); } catch { }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private void HandleBlockUp(KeyStateChangedEventArgs e)
    {
        CancellationTokenSource? ctsToCancel;
        bool wasHoldStarted;
        DateTimeOffset? downTimestamp;
        TimeSpan duration;

        lock (_holdLock)
        {
            downTimestamp = _blockDownTimestamp;
            if (downTimestamp == null)
                return;
            wasHoldStarted = _holdStarted;
            duration = e.HoldDuration ?? (e.Timestamp - downTimestamp.Value);
            ctsToCancel = _holdCts;
            _holdCts = null;
            _blockDownTimestamp = null;
            _holdStarted = false;
        }

        try { ctsToCancel?.Cancel(); } catch (Exception ex) { _logger.LogDebug(ex, "[HotkeyBroker.HandleBlockUp] Hold CTS cancel failed [ErrorCode=HOTKEY_CANCEL_FAIL]"); }
        ctsToCancel?.Dispose();

        if (wasHoldStarted)
        {
            var holdEnd = new HotkeyHoldEventArgs(HotkeyEventType.Block, HotkeyHoldPhase.End, duration, DateTimeOffset.Now, BlockId)
                { ReleasePoint = e.ReleasePoint };
            BlockHoldStateChanged?.Invoke(this, holdEnd);
            _logger.LogDebug("Block hold ended duration {Duration}ms", duration.TotalMilliseconds);
        }
        else
        {
            if (_appLifecycle.IsPaused)
            {
                _logger.LogDebug("Block tap suppressed by paused");
            }
            else
            {
                var hotkeyEvent = new HotkeyEvent(HotkeyEventType.Block, DateTimeOffset.Now, duration, false);
                HotkeyFired?.Invoke(this, hotkeyEvent);
                _logger.LogDebug("Block tap fired duration {Duration}ms", duration.TotalMilliseconds);
            }
        }

    }
}
