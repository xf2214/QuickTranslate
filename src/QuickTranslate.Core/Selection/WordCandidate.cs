using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;

namespace QuickTranslate.Core.Selection;

public record WordCandidate(int LineIndex, int WordIndex, PhysicalRect Box, string Text, float Confidence)
{
    internal IReadOnlyList<OcrSubword>? Subwords { get; init; }

    internal PhysicalRect? FindSubwordBox(int start, int length)
    {
        if (Subwords is not null)
        {
            foreach (var subword in Subwords)
            {
                if (subword.Start == start && subword.Length == length && !subword.Box.IsEmpty)
                    return subword.Box;
            }
        }

        return null;
    }
}
