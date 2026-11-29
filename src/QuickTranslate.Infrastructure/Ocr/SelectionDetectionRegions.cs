using System.Buffers;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using QuickTranslate.Core.Geometry;

namespace QuickTranslate.Infrastructure.Ocr;

internal static class SelectionDetectionRegions
{
    private const int FullFrameLimit = 1920;
    private const int TileSide = 1536;
    private const int TileOverlap = 64;
    private const int BackgroundMargin = 32;
    private const int SeamTolerance = 12;
    private const int RgbMask = 0x00ffffff;

    internal readonly record struct Detection(PhysicalRect Region, PhysicalRect Box);

    internal static bool UsesRegions(int width, int height) => Math.Max(width, height) > FullFrameLimit;

    internal static IReadOnlyList<PhysicalRect> Plan(Bitmap frame, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frameBounds = new PhysicalRect(0, 0, frame.Width, frame.Height);
        var row = ArrayPool<int>.Shared.Rent(frame.Width);
        try
        {
            var pixels = frame.LockBits(new Rectangle(0, 0, frame.Width, frame.Height),
                ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                var content = TrimUniformMargins(pixels, frameBounds, row, ct);
                if (content.IsEmpty) return [];
                if (content.Width <= TileSide && content.Height <= TileSide) return [content];

                var regions = new List<PhysicalRect>();
                var seen = new HashSet<PhysicalRect>();
                // Split the content evenly so one extra pixel cannot create a narrow
                // tile that only repeats a neighboring tile's overlap.
                int columns = 1 + (content.Width - 1) / TileSide;
                int rows = 1 + (content.Height - 1) / TileSide;
                for (int rowIndex = 0; rowIndex < rows; rowIndex++)
                {
                    int top = content.Top + rowIndex * content.Height / rows;
                    int bottom = content.Top + (rowIndex + 1) * content.Height / rows;
                    for (int column = 0; column < columns; column++)
                    {
                        int left = content.Left + column * content.Width / columns;
                        int right = content.Left + (column + 1) * content.Width / columns;
                        var core = new PhysicalRect(left, top, right - left, bottom - top);
                        var tile = Pad(core, TileOverlap, content);
                        var region = TrimUniformMargins(pixels, tile, row, ct);
                        if (!region.IsEmpty && seen.Add(region)) regions.Add(region);
                    }
                }
                return regions;
            }
            finally
            {
                frame.UnlockBits(pixels);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(row);
        }
    }

    // Remove only exactly uniform RGB margins. This keeps faint and inverted
    // text as well as multicolor content, with context for the detector.
    private static PhysicalRect TrimUniformMargins(
        BitmapData pixels, PhysicalRect region, int[] row, CancellationToken ct)
    {
        var start = IntPtr.Add(pixels.Scan0, region.Y * pixels.Stride + region.X * sizeof(int));
        int background = Marshal.ReadInt32(start) & RgbMask;
        int left = region.Width, right = -1, top = -1, bottom = -1;
        for (int y = 0; y < region.Height; y++)
        {
            ct.ThrowIfCancellationRequested();
            Marshal.Copy(IntPtr.Add(start, y * pixels.Stride), row, 0, region.Width);
            int first = 0;
            while (first < region.Width && (row[first] & RgbMask) == background) first++;
            if (first == region.Width) continue;

            int last = region.Width - 1;
            while (last > first && (row[last] & RgbMask) == background) last--;
            left = Math.Min(left, first);
            right = Math.Max(right, last);
            if (top < 0) top = y;
            bottom = y;
        }

        if (top < 0) return PhysicalRect.Empty;
        return Pad(new PhysicalRect(region.X + left, region.Y + top, right - left + 1, bottom - top + 1),
            BackgroundMargin, region);
    }

    private static PhysicalRect Pad(PhysicalRect box, int margin, PhysicalRect limit)
    {
        int x = Math.Max(limit.Left, box.Left - margin);
        int y = Math.Max(limit.Top, box.Top - margin);
        return new PhysicalRect(x, y, Math.Min(limit.Right, box.Right + margin) - x,
            Math.Min(limit.Bottom, box.Bottom + margin) - y);
    }

    internal static List<PhysicalRect> MergeDetections(IReadOnlyList<Detection> detections, CancellationToken ct)
    {
        var parents = new int[detections.Count];
        for (int i = 0; i < parents.Length; i++) parents[i] = i;

        for (int i = 0; i < detections.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            for (int j = 0; j < i; j++)
            {
                if (IsSameLine(detections[j], detections[i]))
                    parents[FindRoot(parents, i)] = FindRoot(parents, j);
            }
        }

        var merged = new Dictionary<int, PhysicalRect>();
        for (int i = 0; i < detections.Count; i++)
        {
            int root = FindRoot(parents, i);
            var box = detections[i].Box;
            merged[root] = merged.TryGetValue(root, out var previous) ? Union(previous, box) : box;
        }
        return merged.Values.OrderBy(box => box.Top).ThenBy(box => box.Left).ToList();
    }

    private static int FindRoot(int[] parents, int index)
    {
        while (index != parents[index])
        {
            parents[index] = parents[parents[index]];
            index = parents[index];
        }
        return index;
    }

    private static bool IsSameLine(Detection a, Detection b)
    {
        if (a.Region == b.Region || !a.Region.Intersects(b.Region) || !a.Box.Intersects(b.Box)) return false;

        int commonHeight = Math.Min(a.Box.Bottom, b.Box.Bottom) - Math.Max(a.Box.Top, b.Box.Top);
        if (commonHeight * 3 < 2 * Math.Min(a.Box.Height, b.Box.Height)) return false;

        int commonWidth = Math.Min(a.Box.Right, b.Box.Right) - Math.Max(a.Box.Left, b.Box.Left);
        if (commonWidth * 2 >= Math.Min(a.Box.Width, b.Box.Width)) return true;

        if (a.Region.Left > b.Region.Left) (a, b) = (b, a);
        // A wide line can extend well beyond the overlap. Join fragments only
        // if both extend to their respective edges across the same seam.
        return a.Region.Left < b.Region.Left && a.Region.Right < b.Region.Right && commonWidth >= SeamTolerance &&
            a.Box.Right >= a.Region.Right - SeamTolerance &&
            b.Box.Left <= b.Region.Left + SeamTolerance;
    }

    private static PhysicalRect Union(PhysicalRect a, PhysicalRect b)
    {
        int x = Math.Min(a.Left, b.Left);
        int y = Math.Min(a.Top, b.Top);
        return new PhysicalRect(x, y, Math.Max(a.Right, b.Right) - x, Math.Max(a.Bottom, b.Bottom) - y);
    }
}
