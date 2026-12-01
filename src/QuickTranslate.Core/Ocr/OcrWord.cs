using QuickTranslate.Core.Geometry;

namespace QuickTranslate.Core.Ocr;

public record OcrWord(PhysicalRect Box, string Text, float Confidence, int LineIndex)
{
    /// <summary>Optional identifier parts with offsets into Text and boxes in screen pixels.</summary>
    public IReadOnlyList<OcrSubword>? Subwords { get; init; }
}

public readonly record struct OcrSubword(int Start, int Length, PhysicalRect Box);
