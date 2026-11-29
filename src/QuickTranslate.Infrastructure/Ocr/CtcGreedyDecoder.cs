using System.Numerics;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace QuickTranslate.Infrastructure.Ocr;

internal static class CtcGreedyDecoder
{
    internal static (string Text, float Confidence) DecodeTensor(Tensor<float> tensor, string[] dictionary)
    {
        ArgumentNullException.ThrowIfNull(tensor);
        var shape = tensor.Dimensions;
        int steps, classes;
        if (shape.Length == 3 && shape[0] == 1) { steps = shape[1]; classes = shape[2]; }
        else if (shape.Length == 2) { steps = shape[0]; classes = shape[1]; }
        else throw new ArgumentException("CTC output must have shape [1, T, C] or [T, C].", nameof(tensor));

        // ORT returns a contiguous DenseTensor backed by the output OrtValue.
        // Consume its memory while the inference outputs are alive, avoiding a
        // T*C managed copy (18710 labels can make that copy many MB per line).
        if (tensor is DenseTensor<float> dense && !dense.IsReversedStride)
            return Decode(dense.Buffer.Span, steps, classes, dictionary);

        // Preserve logical element order for other Tensor implementations.
        return Decode(tensor.ToArray(), steps, classes, dictionary);
    }

    internal static (string Text, float Confidence)[] DecodeBatch(Tensor<float> tensor, string[] dictionary)
    {
        ArgumentNullException.ThrowIfNull(tensor);
        ArgumentNullException.ThrowIfNull(dictionary);
        var shape = tensor.Dimensions;
        int batchSize, steps, classes;
        if (shape.Length == 3) { batchSize = shape[0]; steps = shape[1]; classes = shape[2]; }
        else if (shape.Length == 2) { batchSize = 1; steps = shape[0]; classes = shape[1]; }
        else throw new ArgumentException("CTC output must have shape [N, T, C] or [T, C].", nameof(tensor));

        var results = new (string Text, float Confidence)[batchSize];
        int itemLen = steps * classes;
        if (tensor is DenseTensor<float> dense && !dense.IsReversedStride)
        {
            var span = dense.Buffer.Span;
            for (int b = 0; b < batchSize; b++)
            {
                results[b] = Decode(span.Slice(b * itemLen, itemLen), steps, classes, dictionary);
            }
            return results;
        }

        var array = tensor.ToArray();
        var arraySpan = array.AsSpan();
        for (int b = 0; b < batchSize; b++)
        {
            results[b] = Decode(arraySpan.Slice(b * itemLen, itemLen), steps, classes, dictionary);
        }
        return results;
    }

    internal static (string Text, float Confidence) Decode(ReadOnlySpan<float> probs, int T, int C, string[] dict)
    {
        ArgumentNullException.ThrowIfNull(dict);
        ArgumentOutOfRangeException.ThrowIfNegative(T);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(C);
        if ((long)T * C != probs.Length)
            throw new ArgumentException("CTC output length does not match T*C.", nameof(probs));
        if (dict.Length != C)
            throw new ArgumentException("CTC dictionary label count must match output classes.", nameof(dict));

        // PaddleOCR CTC 布局：blank 固定在 index 0，字典字符从 1 开始，空格在末位 C-1。
        // dict 数组由 BuildCharDictionary 按同一布局构建（dict[i] 即 label i 的字符）。
        int blankIdx = 0;
        var sb = new System.Text.StringBuilder();
        int prevIdx = -1;

        // 置信度 = 实际输出字符的时间步平均概率（PaddleOCR 同口径）。
        // 部分 ONNX 导出图内含 softmax（行和≈1），部分输出原始 logits；
        // 以首行检测：未归一化时对命中时间步单独做 softmax 取概率。
        bool normalized = IsProbabilityRow(probs, C);
        double confSum = 0;
        int confCount = 0;

        for (int t = 0; t < T; t++)
        {
            var row = probs.Slice(t * C, C);
            int bestIdx = FindBestClass(row, out float bestVal);

            if (bestIdx != blankIdx && bestIdx != prevIdx)
            {
                sb.Append(dict[bestIdx]);
                confSum += normalized ? bestVal : SoftmaxAtMaximum(row, bestVal);
                confCount++;
            }
            prevIdx = bestIdx;
        }

        float confidence = confCount > 0 ? (float)(confSum / confCount) : 0f;
        return (sb.ToString().Trim(), confidence);
    }

    private static int FindBestClass(ReadOnlySpan<float> row, out float bestValue)
    {
        bestValue = float.MinValue;
        int bestIndex = 0;
        int start = 0;
        while (start < row.Length)
        {
            int end = row.Length;
            if (Vector.IsHardwareAccelerated && row.Length - start >= Vector<float>.Count)
            {
                end = start + Vector<float>.Count;
                var values = new Vector<float>(row.Slice(start));
                if (!Vector.GreaterThanAny(values, new Vector<float>(bestValue)))
                {
                    start = end;
                    continue;
                }
            }

            // Only scan groups that may contain a new peak. Strict comparison
            // preserves the first tied label and skips NaN in either path.
            for (int i = start; i < end; i++)
            {
                if (row[i] > bestValue)
                {
                    bestValue = row[i];
                    bestIndex = i;
                }
            }
            start = end;
        }

        return bestIndex;
    }

    private static bool IsProbabilityRow(ReadOnlySpan<float> probs, int C)
    {
        if (probs.Length < C) return false;
        double sum = 0;
        for (int c = 0; c < C; c++) sum += probs[c];
        return Math.Abs(sum - 1.0) < 0.05;
    }

    private static float SoftmaxAtMaximum(ReadOnlySpan<float> row, float maximum)
    {
        // The selected logit is the row maximum, so its shifted exponential is 1.
        double sumExp = 0;
        foreach (float value in row)
            sumExp += Math.Exp(value - maximum);
        return (float)(1.0 / sumExp);
    }
}
