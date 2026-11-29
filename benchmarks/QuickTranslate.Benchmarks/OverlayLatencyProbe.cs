using QuickTranslate.Core.Geometry;

namespace QuickTranslate.Benchmarks;

internal sealed class OverlayLatencyProbe(PhysicalPoint anchor, TimeProvider? clock = null)
{
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(5);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly TaskCompletionSource<double> _preview = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<double> _finalSelection = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _startedAt;

    public Task<double> Preview => _preview.Task;
    public Task<double> FinalSelection => _finalSelection.Task;
    public TimeSpan RemainingTime
    {
        get
        {
            var remaining = AttemptTimeout - _clock.GetElapsedTime(_startedAt);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
    }

    public void Start() => _startedAt = _clock.GetTimestamp();

    public void Observe(bool preview, PhysicalRect box)
    {
        if (!box.Contains(anchor)) return;
        var elapsed = _clock.GetElapsedTime(_startedAt);
        if (elapsed <= AttemptTimeout)
            (preview ? _preview : _finalSelection).TrySetResult(elapsed.TotalMilliseconds);
    }
}
