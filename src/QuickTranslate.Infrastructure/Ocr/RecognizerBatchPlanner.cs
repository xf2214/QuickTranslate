namespace QuickTranslate.Infrastructure.Ocr;

internal static class RecognizerBatchPlanner
{
    private const int TensorWidthAlignment = 32;
    private const int MinimumSavingPercent = 20;

    internal static int AlignTensorWidth(int inputWidth)
        => (inputWidth + TensorWidthAlignment - 1) / TensorWidthAlignment * TensorWidthAlignment;

    /// <summary>Returns a mapping from inference position to original prepared-line index.</summary>
    internal static int[]? TryGroupByWidth(int[] inputWidths, int maxBatchSize)
    {
        if (inputWidths.Length <= maxBatchSize) return null;

        long originalWidth = GetPaddedWidth(inputWidths, maxBatchSize);
        long requiredSaving = (originalWidth * MinimumSavingPercent + 99) / 100;
        long individuallyAlignedWidth = inputWidths.Sum(width => (long)AlignTensorWidth(width));
        // Skip sorting if even grouping by each row's exact width cannot save enough.
        if (originalWidth - individuallyAlignedWidth < requiredSaving) return null;

        var order = Enumerable.Range(0, inputWidths.Length)
            .OrderBy(index => AlignTensorWidth(inputWidths[index])).ToArray();
        long groupedWidth = GetPaddedWidth(inputWidths, maxBatchSize, order);
        // The shorter final batch can be more efficient at either end of the width range.
        if (inputWidths.Length % maxBatchSize != 0)
        {
            long descendingWidth = GetPaddedWidth(inputWidths, maxBatchSize, order, reverse: true);
            if (descendingWidth < groupedWidth)
            {
                Array.Reverse(order);
                groupedWidth = descendingWidth;
            }
        }

        return originalWidth - groupedWidth >= requiredSaving ? order : null;
    }

    private static long GetPaddedWidth(int[] widths, int maxBatchSize, int[]? order = null, bool reverse = false)
    {
        long total = 0;
        for (int start = 0; start < widths.Length; start += maxBatchSize)
        {
            int count = Math.Min(maxBatchSize, widths.Length - start);
            int batchWidth = 0;
            for (int position = start; position < start + count; position++)
            {
                int index = reverse ? widths.Length - 1 - position : position;
                batchWidth = Math.Max(batchWidth, widths[order?[index] ?? index]);
            }

            total += (long)count * AlignTensorWidth(batchWidth);
        }

        return total;
    }
}
