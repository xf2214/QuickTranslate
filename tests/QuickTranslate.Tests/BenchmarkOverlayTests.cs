using QuickTranslate.Benchmarks;
using QuickTranslate.Core.Geometry;
using Xunit;

namespace QuickTranslate.Tests;

public sealed class BenchmarkOverlayTests
{
    [Fact]
    public void PreviewAndUnrelatedBoxesDoNotCompleteFinalSelection()
    {
        var probe = new OverlayLatencyProbe(new PhysicalPoint(35, 30));
        probe.Start();

        probe.Observe(preview: true, new PhysicalRect(0, 0, 300, 200));
        probe.Observe(preview: false, new PhysicalRect(80, 80, 10, 10));

        Assert.True(probe.Preview.IsCompletedSuccessfully);
        Assert.False(probe.FinalSelection.IsCompleted);

        probe.Observe(preview: false, new PhysicalRect(20, 20, 50, 20));

        Assert.True(probe.FinalSelection.IsCompletedSuccessfully);
        Assert.True(probe.FinalSelection.Result >= probe.Preview.Result);
    }

    [Fact]
    public void SelectionAfterTheDeadlineDoesNotCountEvenDuringTheHotkeyCallback()
    {
        var clock = new ManualClock();
        var probe = new OverlayLatencyProbe(new PhysicalPoint(35, 30), clock);
        probe.Start();

        clock.Timestamp = TimeSpan.FromMilliseconds(100).Ticks;
        probe.Observe(preview: true, new PhysicalRect(0, 0, 300, 200));
        clock.Timestamp = TimeSpan.FromMilliseconds(5001).Ticks;
        probe.Observe(preview: false, new PhysicalRect(20, 20, 50, 20));

        Assert.Equal(100d, probe.Preview.Result);
        Assert.False(probe.FinalSelection.IsCompleted);
        Assert.Equal(TimeSpan.Zero, probe.RemainingTime);
    }

    [Fact]
    public void NoCompletedSelectionsHaveNoLatencyPercentiles()
    {
        var metric = BenchmarksRunner.SummarizeOverlayLatency("WordHotkeyToSelection", [], 5, "");

        Assert.Equal(5, metric.AttemptCount);
        Assert.Equal(0, metric.SampleCount);
        Assert.Null(metric.P50);
        Assert.Null(metric.P95);
    }

    [Fact]
    public void PartialRunsReportTheAttemptCountAlongsideCompletedSamples()
    {
        var metric = BenchmarksRunner.SummarizeOverlayLatency("WordHotkeyToSelection", [80, 20, 40], 5, "");

        Assert.Equal(5, metric.AttemptCount);
        Assert.Equal(3, metric.SampleCount);
        Assert.Equal(40d, metric.P50);
        Assert.Equal(80d, metric.P95);
    }

    private sealed class ManualClock : TimeProvider
    {
        public long Timestamp { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Timestamp;
    }
}
