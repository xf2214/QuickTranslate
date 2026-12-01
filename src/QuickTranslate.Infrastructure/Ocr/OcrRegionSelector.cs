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
        PhysicalRect anchorBox = selected[0];
        double bestDistanceSquared = double.PositiveInfinity;
        foreach (var box in selected)
        {
            double distanceSquared = box.DistanceSquaredTo(anchor);
            if (distanceSquared < bestDistanceSquared)
            {
                bestDistanceSquared = distanceSquared;
                anchorBox = box;
                if (distanceSquared == 0) break;
            }
        }

        var options = SelectionOptions.Default;
        double maxDistance = Math.Max(options.MaxAnchorDistanceBase, anchorBox.Height * options.BlockMaxAnchorDistanceFactor);
        if (bestDistanceSquared > maxDistance * maxDistance)
            return selected;

        var overlapping = selected.FindAll(box => HorizontalOverlap(box, anchorBox) > 0);
        if (overlapping.Count <= 1 || overlapping.Count == selected.Count)
            return overlapping;

        // An indented first line and a short tail can miss each other. An
        // intervening body row can connect them if it overlaps both. Use
        // only direct anchor overlaps as support to prevent chain growth.
        selected.RemoveAll(box => HorizontalOverlap(box, anchorBox) <= 0 &&
            !HasSupportingRow(box, anchorBox, overlapping, options));
        return selected;
    }

    private static bool HasSupportingRow(
        PhysicalRect box, PhysicalRect anchor, List<PhysicalRect> overlapping, SelectionOptions options)
    {
        float maxLeftDelta = anchor.Height * options.BlockMaxLeftEdgeDeltaFactor;
        float minHeight = anchor.Height * options.BlockMinHeightRatio;
        float maxHeight = anchor.Height * options.BlockMaxHeightRatio;
        if (Math.Abs(box.Left - anchor.Left) > maxLeftDelta || box.Height < minHeight || box.Height > maxHeight)
            return false;

        float maxGap = anchor.Height * options.BlockMaxVerticalGapFactor;
        int boxCenter = box.Top + box.Bottom;
        int anchorCenter = anchor.Top + anchor.Bottom;
        int firstCenter = Math.Min(boxCenter, anchorCenter);
        int lastCenter = Math.Max(boxCenter, anchorCenter);
        bool hasSupport = false;
        foreach (var support in overlapping)
        {
            int supportCenter = support.Top + support.Bottom;
            // A direct match on the same row takes priority over inference.
            if (Math.Abs(boxCenter - supportCenter) < Math.Min(box.Height, support.Height))
                return false;
            if (hasSupport || supportCenter <= firstCenter || supportCenter >= lastCenter)
                continue;

            int verticalGap = Math.Max(box.Top, support.Top) - Math.Min(box.Bottom, support.Bottom);
            hasSupport = verticalGap <= maxGap && support.Height >= minHeight && support.Height <= maxHeight &&
                Math.Abs(box.Left - support.Left) <= maxLeftDelta &&
                HorizontalOverlap(support, anchor) >= Math.Min(support.Width, anchor.Width) * options.BlockMinXOverlap &&
                HorizontalOverlap(support, box) >= Math.Min(support.Width, box.Width) * options.BlockMinXOverlap;
        }

        return hasSupport;
    }

    private static int HorizontalOverlap(PhysicalRect a, PhysicalRect b) =>
        Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
}
