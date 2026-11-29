using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Infrastructure.Ocr;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure;

public class SelectionDetectionRegionsTests
{
    [Theory]
    [InlineData(2048, 1536)]
    [InlineData(2049, 1536)]
    [InlineData(1536, 2048)]
    [InlineData(1536, 2049)]
    public void NearTwoKilopixels_DenseSelectionKeepsTwoBalancedDetectionRegions(int width, int height)
    {
        using var frame = CreateDenseFrame(width, height);
        Assert.True(SelectionDetectionRegions.UsesRegions(width, height));

        var regions = SelectionDetectionRegions.Plan(frame, CancellationToken.None);

        Assert.Equal(2, regions.Count);
        Assert.All(regions, region =>
            Assert.InRange(width > height ? region.Width : region.Height, 1024, 1152));
        Assert.Contains(regions, region => region.Contains(new PhysicalPoint(0, 0)));
        Assert.Contains(regions, region => region.Contains(new PhysicalPoint(width - 1, height - 1)));
    }

    [Fact]
    public void DenseFourK_UsesBalancedRegionsWithNoContainedTailTiles()
    {
        using var frame = CreateDenseFrame(3840, 2160);
        var regions = SelectionDetectionRegions.Plan(frame, CancellationToken.None);

        Assert.InRange(regions.Count, 2, 6);
        foreach (var region in regions)
        {
            Assert.DoesNotContain(regions, other => other != region &&
                other.Left <= region.Left && other.Right >= region.Right &&
                other.Top <= region.Top && other.Bottom >= region.Bottom);
        }
        Assert.Contains(regions, region => region.Contains(new PhysicalPoint(0, 0)));
        Assert.Contains(regions, region => region.Contains(new PhysicalPoint(3839, 2159)));
    }

    private static Bitmap CreateDenseFrame(int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        using var brush = new HatchBrush(HatchStyle.LargeCheckerBoard, Color.Black, Color.White);
        graphics.FillRectangle(brush, 0, 0, width, height);
        return bitmap;
    }
}
