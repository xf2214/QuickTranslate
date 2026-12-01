using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Selection;

namespace QuickTranslate.Infrastructure.Ocr;

internal static class OcrRegionSelector
{
    // Leave a pixel on each side of the divider for ascenders and descenders.
    private const int WordRowDividerPadding = 1;

    internal static int FindUniqueAnchorLine(IReadOnlyList<PhysicalRect> boxes, PhysicalRect frameRegion, PhysicalPoint anchor)
    {
        var localAnchor = new PhysicalPoint(anchor.X - frameRegion.Left, anchor.Y - frameRegion.Top);
        int candidate = -1;
        for (int i = 0; i < boxes.Count; i++)
        {
            if (!boxes[i].Contains(localAnchor)) continue;
            if (candidate >= 0) return -1;
            candidate = i;
        }
        return candidate;
    }

    internal static PhysicalRect ClipWordGeometryToParallelRow(
        IReadOnlyList<PhysicalRect> detections, PhysicalRect detection, PhysicalRect recognitionBox)
    {
        int center2 = detection.Top + detection.Bottom;
        int top = recognitionBox.Top;
        int bottom = recognitionBox.Bottom;
        foreach (var other in detections)
        {
            if (!recognitionBox.Intersects(other)) continue;

            int horizontalOverlap = Math.Min(detection.Right, other.Right) - Math.Max(detection.Left, other.Left);
            int otherCenter2 = other.Top + other.Bottom;
            // Ignore side-by-side boxes and near-coincident centers from fragments of one row.
            if (2 * horizontalOverlap < Math.Min(detection.Width, other.Width) ||
                Math.Abs(otherCenter2 - center2) < Math.Min(detection.Height, other.Height) * 0.7)
                continue;

            int divider4 = center2 + otherCenter2;
            if (otherCenter2 < center2)
                top = Math.Max(top, divider4 / 4 - WordRowDividerPadding);
            else
                bottom = Math.Min(bottom, (divider4 + 3) / 4 + WordRowDividerPadding);
        }

        return bottom - top >= Math.Max(6, recognitionBox.Height / 3)
            ? new PhysicalRect(recognitionBox.X, top, recognitionBox.Width, bottom - top)
            : recognitionBox;
    }

    internal static List<PhysicalRect> FilterByFocusBand(
        List<PhysicalRect> boxes, PhysicalRect frameRegion, PhysicalRect? focusBand)
    {
        if (!focusBand.HasValue) return boxes;
        var band = focusBand.Value;
        var selected = boxes.Where(b => b.Y + frameRegion.Y < band.Bottom
            && b.Bottom + frameRegion.Y > band.Top).ToList();

        // The 2px-wide focus marker is used only by Block mode: unlike
        // Word mode (which passes a full-width focus strip), it also encodes
        // the horizontal cursor coordinate. Detect the anchor's text column
        // before running expensive ONNX recognition on the neighboring column.
        // Keep the legacy vertical-only behavior if no nearby anchor exists:
        // the pointer may be between rows, in an image, or outside the text.
        if (band.Width > 4 || selected.Count <= 1)
            return selected;

        var anchor = new PhysicalPoint(band.Left + band.Width / 2 - frameRegion.Left,
            band.Top + band.Height / 2 - frameRegion.Top);
        PhysicalRect column = selected[0];
        double bestDistanceSquared = double.PositiveInfinity;
        foreach (var box in selected)
        {
            double distanceSquared = box.DistanceSquaredTo(anchor);
            if (distanceSquared < bestDistanceSquared)
            {
                bestDistanceSquared = distanceSquared;
                column = box;
                if (distanceSquared == 0) break;
            }
        }

        var options = SelectionOptions.Default;
        double maxDistance = Math.Max(options.MaxAnchorDistanceBase, column.Height * options.BlockMaxAnchorDistanceFactor);
        if (bestDistanceSquared > maxDistance * maxDistance)
            return selected;

        // Intersect the actual anchor line's horizontal span, rather than
        // requiring every row to include the cursor X: indented/short tail
        // rows in a paragraph can be narrower than the pointer coordinate.
        return selected.Where(box =>
            Math.Min(box.Right, column.Right) > Math.Max(box.Left, column.Left)).ToList();
    }
}
