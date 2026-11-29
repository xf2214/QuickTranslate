using QuickTranslate.Infrastructure.Ocr;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure;

public class DetectorMaskClosingTests
{
    [Theory]
    [InlineData(0, 4)]
    [InlineData(4, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 67)]
    [InlineData(67, 1)]
    [InlineData(2, 3)]
    [InlineData(31, 7)]
    [InlineData(32, 7)]
    [InlineData(65, 11)]
    public void CloseMask_MatchesPixelNeighborhoodDefinition(int width, int height)
    {
        var random = new Random(314);
        byte[] background = [0, 2, 255];
        foreach (int foregroundPercent in new[] { 0, 5, 50, 95, 100 })
        {
            var mask = new byte[width * height];
            for (int i = 0; i < mask.Length; i++)
                mask[i] = random.Next(100) < foregroundPercent ? (byte)1
                    : background[random.Next(background.Length)];

            var dilated = Filter(mask, neighborhood => neighborhood.Any(value => value == 1));
            var expected = Filter(dilated, neighborhood => neighborhood.All(value => value == 1));

            Assert.Equal(expected, PaddleOcrV6Engine.CloseMask(mask, width, height));
        }

        byte[] Filter(byte[] input, Func<IEnumerable<byte>, bool> select)
        {
            var result = new byte[input.Length];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    result[y * width + x] = select(Neighbors(input, x, y)) ? (byte)1 : (byte)0;
            return result;
        }

        IEnumerable<byte> Neighbors(byte[] input, int x, int y)
        {
            for (int dy = Math.Max(0, y - 1); dy <= Math.Min(height - 1, y + 1); dy++)
                for (int dx = Math.Max(0, x - 1); dx <= Math.Min(width - 1, x + 1); dx++)
                    yield return input[dy * width + dx];
        }
    }
}
