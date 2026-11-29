using QuickTranslate.Infrastructure.Ocr;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure;

public class RecognitionWidthGroupingTests
{
    [Fact]
    public void MixedWidths_UseSameNumberOfBatchesAndKeepOriginalLineIndexes()
    {
        int[] widths = [64, 1600, 64, 64, 64, 64, 64, 64, 64];

        var order = RecognizerBatchPlanner.TryGroupByWidth(widths, maxBatchSize: 8);

        Assert.NotNull(order);
        Assert.Equal(new[] { 0, 2, 3, 4, 5, 6, 7, 8, 1 }, order);
        Assert.Equal(2, order.Chunk(8).Count());
    }

    [Fact]
    public void ShortRemainder_CanGroupNarrowRowsAfterAFullWideBatch()
    {
        int[] widths = [64, 1920, 64, 1920, 64, 1920, 64, 1920, 64, 1920, 1920, 1920, 1920];

        var order = RecognizerBatchPlanner.TryGroupByWidth(widths, maxBatchSize: 8);

        Assert.NotNull(order);
        Assert.All(order[..8], index => Assert.Equal(1920, widths[index]));
        Assert.All(order[8..], index => Assert.Equal(64, widths[index]));
        Assert.Equal(Enumerable.Range(0, widths.Length), order.Order());
    }

    [Fact]
    public void SingleBatch_DoesNotAddAnInferenceCall()
    {
        int[] widths = [48, 2560, 64, 64, 128, 200, 48, 48];

        Assert.Null(RecognizerBatchPlanner.TryGroupByWidth(widths, maxBatchSize: 8));
    }

    [Fact]
    public void NearUniformWidths_AreNotReorderedForMinorSavings()
    {
        int[] widths = [96, 100, 96, 100, 96, 100, 96, 100, 96, 100, 96, 100, 96, 100, 96, 100];

        Assert.Null(RecognizerBatchPlanner.TryGroupByWidth(widths, maxBatchSize: 8));
    }

    [Fact]
    public void AlreadyGroupedWidths_KeepExistingBatchAndReadingOrder()
    {
        int[] widths = [1600, 1600, 1600, 1600, 1600, 1600, 1600, 1600, 64, 64, 64, 64, 64];

        Assert.Null(RecognizerBatchPlanner.TryGroupByWidth(widths, maxBatchSize: 8));
    }
}
