using QuickTranslate.Core.Geometry;
using QuickTranslate.Infrastructure.Ocr;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure;

public class BlockOcrRegionSelectionTests
{
    [Fact]
    public void BlockFocus_RecognizesOnlyAnchorColumnRatherThanBothPageColumns()
    {
        // A vertical-only focus band causes eight expensive recognizer passes.
        // Four of the rows belong to an unrelated neighboring column.
        var boxes = new List<PhysicalRect>
        {
            new(10, 100, 270, 20), new(510, 100, 270, 20),
            new(10, 130, 270, 20), new(510, 130, 270, 20),
            new(10, 160, 270, 20), new(510, 160, 270, 20),
            new(10, 190, 270, 20), new(510, 190, 270, 20),
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720),
            new PhysicalRect(79, -130, 2, 560));

        Assert.Equal(new[] { boxes[0], boxes[2], boxes[4], boxes[6] }, kept);
    }

    [Fact]
    public void BlockFocus_PreservesIndentedAndShortLinesFromAnchorColumn()
    {
        var boxes = new List<PhysicalRect>
        {
            new(60, 130, 240, 20),  // anchor
            new(80, 160, 120, 20),  // indented short line
            new(60, 190, 50, 20),   // short paragraph tail
            new(600, 130, 240, 20), // other column
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720),
            new PhysicalRect(100, -130, 2, 560));

        Assert.Equal(new[] { boxes[0], boxes[1], boxes[2] }, kept);
    }

    [Theory]
    [InlineData(155, 310)]
    [InlineData(112, 358)]
    public void BlockFocus_PreservesParagraphWhenItsFirstAndLastLinesDoNotOverlap(int x, int y)
    {
        var boxes = new List<PhysicalRect>
        {
            new(125, 300, 170, 20), // indented first line
            new(100, 324, 165, 20), // body spans both ends
            new(100, 348, 20, 20),  // tail ends before the indent
            new(700, 300, 180, 20), // other column
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720), new PhysicalRect(x - 1, y - 120, 2, 240));

        Assert.Equal(boxes.Take(3), kept);
    }

    [Fact]
    public void BlockFocus_AdjacentRowsDoNotChainBeyondDirectlyOverlappingSupport()
    {
        var boxes = new List<PhysicalRect>
        {
            new(125, 300, 170, 20), // anchor
            new(100, 324, 165, 20), // directly overlaps the anchor
            new(100, 348, 20, 20),  // supported paragraph tail
            new(96, 372, 19, 20),   // touches only the tail, beyond the body
            new(97, 324, 20, 20),   // at the same height as the supporting row
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720), new PhysicalRect(154, 190, 2, 240));

        Assert.Equal(boxes.Take(3), kept);
    }

    [Theory]
    [InlineData(348)]
    [InlineData(351)]
    public void BlockFocus_PrefersDirectAnchorOverlapWhenAParallelRowCouldBeInferred(int bodyRowTop)
    {
        var boxes = new List<PhysicalRect>
        {
            new(125, 300, 170, 20), // anchor
            new(100, 324, 165, 20), // preceding body row reaches the sidebar
            new(100, 348, 20, 20),  // sidebar has no direct anchor overlap
            new(125, bodyRowTop, 170, 20),
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720), new PhysicalRect(154, 190, 2, 240));

        Assert.Equal(new[] { boxes[0], boxes[1], boxes[3] }, kept);
    }

    [Fact]
    public void BlockFocus_DoesNotAdmitSidebarFromBodyBeyondIt()
    {
        var boxes = new List<PhysicalRect>
        {
            new(125, 300, 170, 20), // anchor
            new(125, 324, 170, 20), // body before the sidebar does not reach it
            new(100, 348, 20, 20),
            new(100, 372, 165, 20), // only the later body row reaches the sidebar
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720), new PhysicalRect(154, 190, 2, 240));

        Assert.Equal(new[] { boxes[0], boxes[1], boxes[3] }, kept);
    }

    [Fact]
    public void BlockFocus_WhenAnchorNotNearDetectedText_PreservesCandidatesForFallback()
    {
        var boxes = new List<PhysicalRect>
        {
            new(30, 100, 210, 20),
            new(500, 130, 210, 20),
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720),
            new PhysicalRect(1080, -130, 2, 560));

        Assert.Equal(boxes, kept);
    }

    [Theory]
    [InlineData(81)]
    [InlineData(79)]
    public void BlockFocus_PreservesNearestRowEvenWhenAnotherColumnCrossesCursorX(int anchorX)
    {
        var boxes = new List<PhysicalRect>
        {
            new(10, 100, 70, 18),
            new(20, 123, 59, 18),
            new(80, 128, 130, 18)
        };
        var frame = new PhysicalRect(-850, 320, 800, 720);
        var marker = new PhysicalRect(frame.X + anchorX - 1, frame.Y + 109 - 120, 2, 240);

        var kept = OcrRegionSelector.FilterByFocusBand(boxes, frame, marker);

        Assert.Equal(new[] { boxes[0], boxes[1] }, kept);
    }

    [Fact]
    public void BlockFocus_UsesMarkerCenterAtFirstPixelOfDetectedRow()
    {
        var boxes = new List<PhysicalRect> { new(10, 125, 70, 18), new(80, 100, 130, 18) };
        var kept = OcrRegionSelector.FilterByFocusBand(boxes, new PhysicalRect(0, 0, 800, 720),
            new PhysicalRect(79, -11, 2, 240));

        Assert.Equal(boxes[1], Assert.Single(kept));
    }

    [Fact]
    public void WordFocus_FullWidthDoesNotDiscardParallelText()
    {
        // Word mode uses a full-width focus strip, not the 2px-wide anchor marker.
        var boxes = new List<PhysicalRect>
        {
            new(30, 100, 210, 20),
            new(500, 100, 210, 20),
        };

        var kept = OcrRegionSelector.FilterByFocusBand(
            boxes, new PhysicalRect(0, 0, 1200, 720),
            new PhysicalRect(0, 80, 1200, 60));

        Assert.Equal(boxes, kept);
    }

    [Theory]
    [InlineData(-550, 520, 0)]
    [InlineData(-400, 520, -1)]
    [InlineData(-260, 520, 1)]
    [InlineData(-550, 530, -1)]
    public void WordAnchor_OnlyPrioritizesAnUnambiguousContainingLine(int x, int y, int expectedIndex)
    {
        PhysicalRect[] boxes =
        [
            new(30, 100, 210, 20),
            new(170, 100, 210, 20),
        ];
        var frameRegion = new PhysicalRect(-600, 410, 420, 200);

        Assert.Equal(expectedIndex,
            OcrRegionSelector.FindUniqueAnchorLine(boxes, frameRegion, new PhysicalPoint(x, y)));
    }
}
