using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Ocr;
using QuickTranslate.Tests.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace QuickTranslate.Tests;

// 与 ModelValidationTests / OcrEngineFallbackTests 共享集合（环境变量互斥）。
// 本文件验证「真实 PP-OCRv6 模型 + 配套字典」的端到端识别正确性：
// 历史回归 = rec.onnx(18710类) 误配 ppocr_keys_v1.txt(6623行) 且
// CTC 解码 blank/空格布局写反，导致识别结果全乱码。
[Collection("OcrModelTests")]
public class RealOcrRecognitionTests
{
    private readonly ITestOutputHelper _out;
    private static readonly string ModelsDir = GetModelsDir();

    public RealOcrRecognitionTests(ITestOutputHelper output)
    {
        _out = output;
    }

    private static string GetModelsDir()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            Path.Combine(baseDir, "..", "..", "..", "..", "assets", "models"),
            Path.Combine(baseDir, "..", "..", "..", "..", "..", "assets", "models"),
            Path.Combine("assets", "models"),
            @"E:\翻译\assets\models"
        };
        foreach (var c in candidates)
        {
            var full = Path.GetFullPath(c);
            // 目录存在还不够：只有实际包含 onnx 模型才算模型目录
            // （App 项目的 version.json 会传递复制到测试输出 assets\models\ 下，
            //  仅按目录存在判断会误命中只含 version.json 的空壳目录）
            if (Directory.Exists(full) &&
                File.Exists(Path.Combine(full, "det.onnx")) &&
                File.Exists(Path.Combine(full, "rec.onnx")))
            {
                return full;
            }
        }
        return Path.GetFullPath(candidates[0]);
    }

    private static bool ModelsPresent =>
        File.Exists(Path.Combine(ModelsDir, "det.onnx")) &&
        File.Exists(Path.Combine(ModelsDir, "rec.onnx")) &&
        File.Exists(Path.Combine(ModelsDir, "ppocr_keys.txt"));

    private class StubAppDataProvider : IAppDataProvider
    {
        private readonly string _dir;
        public StubAppDataProvider(string dir) { _dir = dir; }
        public string GetAppDataDirectory() => _dir;
        public string GetLogDirectory() => Path.Combine(_dir, "logs");
    }

    private PaddleOcrV6Engine CreateEngine(Func<string, bool>? isPlausibleWord = null, List<SpyLogEntry>? entries = null)
    {
        var logger = new SpyLogger<PaddleOcrV6Engine>(entries ?? []);
        var settings = Options.Create(new AppSettings());
        var stubApp = new StubAppDataProvider(ModelsDir);
        return new PaddleOcrV6Engine(settings, stubApp, logger, isPlausibleWord);
    }

    [Fact]
    public void BatchInputKeepsIdenticalPixelsAndBlackPaddingAcrossWidths()
    {
        using var line = new Bitmap(53, 48, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(line)) g.Clear(Color.FromArgb(151, 63, 23));
        var narrow = new float[3 * 48 * 64];
        var wide = new float[3 * 48 * 128];
        Array.Fill(wide, float.NaN);
        PaddleOcrV6Engine.PreprocessRec(line, narrow, 64);
        PaddleOcrV6Engine.PreprocessRec(line, wide, 128);
        for (int row = 0; row < 3 * 48; row++)
        {
            Assert.True(narrow.AsSpan(row * 64, 64).SequenceEqual(wide.AsSpan(row * 128, 64)));
            Assert.False(wide.AsSpan(row * 128 + 56, 72).ContainsAnyExcept(-1f));
        }
        Assert.Equal((151 / 255f - 0.5f) / 0.5f, wide[12]);
        Assert.Equal((23 / 255f - 0.5f) / 0.5f, wide[2 * 48 * 128 + 12]);
    }

    [Fact]
    public async Task WarmUpRunsOnceAndCancelledInferenceDoesNotPoisonNextRequest()
    {
        if (!ModelsPresent) return;
        using var engine = CreateEngine();
        await engine.WarmUpAsync();
        await engine.WarmUpAsync();
        Assert.Equal(1, engine.CpuWarmupCount);
        using var frame = new ScreenFrame(new Bitmap(1200, 720, PixelFormat.Format32bppArgb),
            new PhysicalRect(0, 0, 1200, 720), MonitorId.Empty);
        using (var g = Graphics.FromImage(frame.Bitmap))
        using (var font = new Font("Segoe UI", 22, GraphicsUnit.Pixel))
        {
            g.Clear(Color.White);
            g.DrawString("Screen sample", font, Brushes.Black, 30, 40);
        }
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(8);
        var error = await Assert.ThrowsAsync<QuickTranslate.Core.Ocr.OcrException>(
            () => engine.RecognizeAsync(frame, cts.Token));
        Assert.Equal(QuickTranslate.Core.Ocr.OcrErrorCode.Cancelled, error.ErrorCode);
        var next = await engine.RecognizeAsync(frame);
        Assert.Contains(next.Lines, line => line.Text.Contains("Screen", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(12, 72, 40)]
    [InlineData(16, 82, 43)]
    public async Task RecognizeWord_TightRowsKeepNeighborInkOutOfWordBoxes(int fontSize, int x, int y)
    {
        if (!ModelsPresent) return;

        var region = new PhysicalRect(-730, 420, 372, 80);
        using var frame = new ScreenFrame(new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb), region, MonitorId.Empty);
        using (var graphics = Graphics.FromImage(frame.Bitmap))
        using (var font = new Font("Segoe UI", fontSize, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var format = (StringFormat)StringFormat.GenericTypographic.Clone())
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            DrawRow(["any", "it", "found", "is", "where"], 44, 31 - fontSize);
            DrawRow(["quick", "the", "jumping", "dogs"], 40, 32);
            DrawRow(["(navigation)", "the", "jumping,", "dogs."], 48, 33 + fontSize);

            void DrawRow(string[] tokens, int left, int top)
            {
                foreach (string token in tokens)
                {
                    graphics.DrawString(token, font, Brushes.Black, left, top, format);
                    left += 4 + (int)Math.Round(graphics.MeasureString(token, font, PointF.Empty, format).Width);
                }
            }
        }

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        // Seed the same-frame cache with unspecialized recognition first.
        var reference = await engine.RecognizeAsync(frame, region, cts.Token, forceCpu: true);
        Assert.Contains(reference.Lines, line => line.Text == "quick the jumping dogs");

        var anchor = new PhysicalPoint(region.X + x, region.Y + y);
        var layout = await engine.RecognizeWordAsync(frame, anchor, region, cts.Token);
        var selection = new WordSelector(new DefaultWordBoxResolver()).SelectWord(layout, anchor);

        Assert.Equal("the", selection.Text);
        Assert.True(selection.Box.Contains(anchor), $"Expected {selection.Box} to contain {anchor}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecognizeWord_UsesAnchorLineForExactHitAndFullBandForFallback(bool numbersOnly)
    {
        if (!ModelsPresent) return;

        using var engine = CreateEngine(word => string.Equals(word, "target", StringComparison.OrdinalIgnoreCase));
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        string target = numbersOnly ? "123456" : "target";
        using var referenceFrame = MakeFrame();
        using var wordFrame = MakeFrame();
        var selector = new WordSelector(new DefaultWordBoxResolver());

        var reference = await engine.RecognizeAsync(referenceFrame, referenceFrame.Region, cts.Token, forceCpu: true);
        Assert.Equal(3, reference.LineCount);
        var targetBox = Assert.Single(reference.Lines.SelectMany(line => line.Words), w => w.Text == target).Box;
        var anchor = new PhysicalPoint(targetBox.Left + targetBox.Width / 2, targetBox.Top + targetBox.Height / 2);
        var expected = selector.SelectWord(reference, anchor);

        var actual = await ((IOcrEngine)engine).RecognizeWordAsync(wordFrame, anchor, wordFrame.Region, cts.Token);

        Assert.Equal(expected.Text, selector.SelectWord(actual, anchor).Text);
        if (numbersOnly)
        {
            Assert.Equal(reference.Lines.Select(line => line.Text), actual.Lines.Select(line => line.Text));
            Assert.True(engine.LastDetCacheHit);
            Assert.Equal(1, engine.LastRecCacheHits);
        }
        else
        {
            Assert.Equal(target, expected.Text);
            Assert.Equal(target, Assert.Single(actual.Lines).Text);
            Assert.True(selector.SelectWord(actual, anchor).Box.Contains(anchor));
        }

        ScreenFrame MakeFrame()
        {
            var bitmap = new Bitmap(380, 96, PixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(bitmap);
            using var font = new Font("Segoe UI", 18, FontStyle.Regular, GraphicsUnit.Pixel);
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            graphics.DrawString("Nearby words on the previous row.", font, Brushes.Black, 20, 4);
            graphics.DrawString(target, font, Brushes.Black, 20, 32);
            graphics.DrawString("Nearby words on the following row.", font, Brushes.Black, 20, 60);
            return new ScreenFrame(bitmap, new PhysicalRect(-700, 420, bitmap.Width, bitmap.Height), MonitorId.Empty);
        }
    }

    [Fact]
    public async Task RecognizeWord_ChoosesLayoutAtItsLastVisibleGlyph()
    {
        if (!ModelsPresent) return;

        const string line = "article VisibleLayoutInterval source";
        const string target = "Layout";
        using var scene = new Bitmap(850, 210, PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(scene);
        using var font = new Font("Segoe UI", 21, FontStyle.Regular, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        format.SetMeasurableCharacterRanges([new CharacterRange(line.IndexOf(target, StringComparison.Ordinal), target.Length)]);
        using var measured = graphics.MeasureCharacterRanges(line, font, new RectangleF(0, 0, scene.Width, 50), format)[0];
        var bounds = measured.GetBounds(graphics);
        float left = 432 - bounds.Right;
        graphics.DrawString(line, font, Brushes.Black, new PointF(left, 92), format);
        graphics.DrawString("This is a controlled sample", font, Brushes.Black, new PointF(325, 60), format);
        graphics.DrawString("For local recognition only", font, Brushes.Black, new PointF(332, 124), format);

        int firstColumn = (int)Math.Floor(left + bounds.Left);
        int endColumn = (int)Math.Ceiling(left + bounds.Right);
        int lastInk = Enumerable.Range(firstColumn, endColumn - firstColumn)
            .Last(x => Enumerable.Range(92, 30).Any(y => scene.GetPixel(x, y).R <= 120));
        var anchor = new PhysicalPoint(lastInk - 1, 110);
        var region = new PhysicalRect(anchor.X - 186, anchor.Y - 40, 372, 80);
        var band = new PhysicalRect(region.X, anchor.Y - 30, region.Width, 60);
        using var frame = new ScreenFrame(scene.Clone(new Rectangle(region.X, region.Y, region.Width, region.Height),
            PixelFormat.Format32bppArgb), region, MonitorId.Empty);
        var logs = new List<SpyLogEntry>();
        using var engine = CreateEngine(word => word is "article" or "source", logs);

        var layout = await engine.RecognizeWordAsync(frame, anchor, band);
        var selection = new WordSelector(new DefaultWordBoxResolver()).SelectWord(layout, anchor);

        Assert.Equal(target, selection.Text);
        Assert.True(selection.Box.Contains(anchor));
        Assert.Contains(logs, entry => entry.Message.StartsWith("WordBox:", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, entry => entry.Message.Contains("VisibleLayoutInterval", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, 62, 1030, 0, 0)]
    [InlineData(true, 62, 1030, 0, 0)]
    [InlineData(false, 840, 999, 2100, 0)]
    [InlineData(true, 62, 1000, 0, 2100)]
    public async Task RecognizeSelection_LargeRectanglePreservesSmallText(bool dark, int x, int y, int seamX, int seamY)
    {
        if (!ModelsPresent) return;

        const int width = 3840;
        const int height = 2160;
        string[] lines =
        [
            "The signal remains stable after the system starts.",
            "Small requests can reuse a recently loaded model.",
            "The application applies settings before sending a request.",
            "Latency includes detection, decoding and selection."
        ];
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var font = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel))
        {
            graphics.Clear(dark ? Color.FromArgb(31, 32, 35) : Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var brush = dark ? Brushes.White : Brushes.Black;
            if (seamX != 0 || seamY != 0)
            {
                // Force separate regions with a one-level color change that is invisible to text detection.
                using var marker = new SolidBrush(dark ? Color.FromArgb(32, 33, 36) : Color.FromArgb(254, 254, 254));
                graphics.FillRectangle(marker, 30, 30, 2, 2);
                graphics.FillRectangle(marker, seamX == 0 ? x : seamX, seamY == 0 ? y + 120 : seamY, 2, 2);
            }
            for (int i = 0; i < lines.Length; i++)
                graphics.DrawString(lines[i], font, brush, x, y + 25 * i);
        }

        var captureRegion = new PhysicalRect(-3840, 110, width, height);
        using var frame = new ScreenFrame(bitmap, captureRegion, MonitorId.Empty);
        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        if (seamX != 0 || seamY != 0)
        {
            var regions = SelectionDetectionRegions.Plan(bitmap, cts.Token);
            Assert.True(regions.Count > 1);
            if (seamX != 0)
                Assert.True(regions.Select(region => region.X).Distinct().Count() > 1);
            else
                Assert.True(regions.Select(region => region.Y).Distinct().Count() > 1);
        }
        var result = await ((IOcrEngine)engine).RecognizeSelectionAsync(frame, cts.Token);

        _out.WriteLine(string.Join("\n", result.Lines.Select(line => line.Text)));
        Assert.Equal(lines.Length, result.LineCount);
        for (int i = 0; i < lines.Length; i++)
        {
            var line = result.Lines[i];
            Assert.Equal(lines[i], line.Text);
            Assert.InRange(line.Box.X - captureRegion.X, x - 12, x + 12);
            Assert.InRange(line.Box.Y - captureRegion.Y, y + 25 * i - 8, y + 25 * i + 12);
        }
    }

    [Fact]
    public async Task RecognizeSelection_MixedWidthRowsPreserveTextAndReadingOrder()
    {
        if (!ModelsPresent) return;

        var lines = Enumerable.Range(0, 16).Select(i => i % 4 == 0
            ? "The desktop application applies the saved configuration before it begins to translate the selected paragraph."
            : "A short line follows.").ToArray();
        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var referenceFrame = MakeFixture();
        using var selectionFrame = MakeFixture();

        var reference = await engine.RecognizeAsync(referenceFrame, cts.Token);
        var selected = await engine.RecognizeSelectionAsync(selectionFrame, cts.Token);

        Assert.Equal(lines.Length, reference.LineCount);
        Assert.Equal(lines.Length, selected.LineCount);
        Assert.Equal(reference.Lines.Select(line => line.Text), selected.Lines.Select(line => line.Text));
        Assert.Equal(reference.Lines.Select(line => line.Box), selected.Lines.Select(line => line.Box));

        ScreenFrame MakeFixture()
        {
            var bitmap = new Bitmap(1200, 720, PixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(bitmap);
            using var font = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel);
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < lines.Length; i++)
                graphics.DrawString(lines[i], font, Brushes.Black, 62, 160 + 25 * i);
            return new ScreenFrame(bitmap, new PhysicalRect(0, 0, 1200, 720), MonitorId.Empty);
        }
    }

    [Theory]
    [InlineData(false, 155, 310)]
    [InlineData(true, 155, 310)]
    [InlineData(true, 112, 358)]
    public async Task RecognizeBlock_PreservesIndentedParagraphWithShortTail(bool useBlockMarker, int x, int y)
    {
        if (!ModelsPresent) return;

        string[] lines = ["An indented first line", "the next line ends with", "it."];
        var region = new PhysicalRect(-720, 210, 1200, 720);
        using var frame = new ScreenFrame(new Bitmap(region.Width, region.Height, PixelFormat.Format32bppArgb), region, MonitorId.Empty);
        using (var graphics = Graphics.FromImage(frame.Bitmap))
        using (var font = new Font("Segoe UI", 22, GraphicsUnit.Pixel))
        using (var format = StringFormat.GenericTypographic)
        {
            graphics.Clear(Color.White);
            graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            graphics.DrawString(lines[0], font, Brushes.Black, 128, 296, format);
            graphics.DrawString(lines[1], font, Brushes.Black, 100, 320, format);
            graphics.DrawString(lines[2], font, Brushes.Black, 100, 344, format);
        }

        var anchor = new PhysicalPoint(region.X + x, region.Y + y);
        var band = useBlockMarker
            ? new PhysicalRect(anchor.X - 1, anchor.Y - 120, 2, 240)
            : new PhysicalRect(region.X, anchor.Y - 120, region.Width, 240);
        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var layout = await engine.RecognizeAsync(frame, band, cts.Token, forceCpu: true);
        var selection = new DefaultBlockSelector().SelectBlock(layout, anchor);

        _out.WriteLine(string.Join("\n", layout.Lines.Select(line => $"{line.Box}: {line.Text}")));
        Assert.Equal(lines, layout.Lines.Select(line => line.Text));
        Assert.Equal(string.Join("\n", lines), selection.BlockText);
        Assert.All(layout.Lines, line => Assert.True(selection.UnionBox.Contains(new PhysicalPoint(line.Box.Left, line.Box.Top))));
    }

    [Theory]
    [InlineData(2048, false)]
    [InlineData(2048, true)]
    [InlineData(2049, false)]
    [InlineData(2049, true)]
    public async Task RecognizeSelection_NearTwoKilopixelsPreservesSmallTextOnGradient(int width, bool dark)
    {
        if (!ModelsPresent) return;

        const int height = 1536;
        const int startY = (height - 25 * 4) / 2;
        string[] lines =
        [
            "The signal remains stable after the system starts.",
            "Small requests can reuse a recently loaded model.",
            "The application applies settings before sending a request.",
            "Latency includes detection, decoding and selection."
        ];
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var frame = new ScreenFrame(bitmap, new PhysicalRect(0, 0, width, height), MonitorId.Empty);
        using (var graphics = Graphics.FromImage(bitmap))
        using (var font = new Font("Segoe UI", 16, FontStyle.Regular, GraphicsUnit.Pixel))
        using (var background = new System.Drawing.Drawing2D.LinearGradientBrush(
            new Rectangle(0, 0, width, height),
            dark ? Color.FromArgb(28, 29, 32) : Color.FromArgb(250, 251, 254),
            dark ? Color.FromArgb(56, 58, 61) : Color.FromArgb(219, 224, 232),
            System.Drawing.Drawing2D.LinearGradientMode.ForwardDiagonal))
        {
            graphics.FillRectangle(background, 0, 0, width, height);
            graphics.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var ink = dark ? Brushes.White : Brushes.Black;
            for (int i = 0; i < lines.Length; i++)
                graphics.DrawString(lines[i], font, ink, 62, startY + 25 * i);
        }

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var result = await engine.RecognizeSelectionAsync(frame, cts.Token);

        Assert.Equal(lines, result.Lines.Select(line => line.Text));
    }

    /// <summary>用 GDI+ 渲染一行已知文本，模拟屏幕截图；dark=true 模拟暗色主题（白字黑底）。</summary>
    private static ScreenFrame RenderLineFrame(string text, int fontPx = 32, int pad = 20, bool dark = false)
    {
        using var probe = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(probe))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        using var font = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        SizeF size;
        using (var mg = Graphics.FromImage(probe))
        {
            size = mg.MeasureString(text, font);
        }

        int w = (int)Math.Ceiling(size.Width) + pad * 2;
        int h = (int)Math.Ceiling(size.Height) + pad * 2;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(dark ? Color.Black : Color.White);
            using var brush = new SolidBrush(dark ? Color.White : Color.Black);
            g.DrawString(text, font, brush, pad, pad);
        }
        return new ScreenFrame(bmp, new PhysicalRect(100, 100, w, h), MonitorId.Empty);
    }

    [Fact]
    public void Dictionary_Labels_Match_Rec_Output_Classes()
    {
        Assert.True(ModelsPresent, $"models not present under {ModelsDir}; skip premise broken");

        // 字典行数（v6 medium 应为 18708）+ blank + 空格 = rec 输出类别数
        var lines = File.ReadAllLines(Path.Combine(ModelsDir, "ppocr_keys.txt"));
        Assert.Equal(18708, lines.Length);

        using var so = new Microsoft.ML.OnnxRuntime.SessionOptions();
        using var sess = new Microsoft.ML.OnnxRuntime.InferenceSession(
            Path.Combine(ModelsDir, "rec.onnx"), so);
        var dims = sess.OutputMetadata.First().Value.Dimensions;
        Assert.Equal(3, dims.Length);
        Assert.Equal(lines.Length + 2, dims[2]); // blank + chars + space
    }

    [Theory]
    [InlineData("Hello QuickTranslate", "hello quicktranslate")]
    [InlineData("translation quality", "translation quality")]
    [InlineData("中文识别测试", "中文识别测试")]
    [InlineData("The quick brown fox jumps over the lazy dog near the river bank", "quick brown fox")]
    public async Task RecognizeAsync_RenderedText_IsRecognizedCorrectly(string text, string expectedSubstring)
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return; // CI 无模型时跳过
        }

        using var engine = CreateEngine();

        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);
        Assert.True(engine.IsAvailable, "engine should be available after warming up");

        using var frame = RenderLineFrame(text);
        var result = await engine.RecognizeAsync(frame, cts.Token);

        var recognized = string.Join(" ", result.Lines.Select(l => l.Text));
        _out.WriteLine($"Input:    '{text}'");
        _out.WriteLine($"Recognized: '{recognized}'");
        _out.WriteLine($"Lines: {result.LineCount}");

        Assert.True(result.LineCount >= 1, "should detect at least one line");
        Assert.Contains(expectedSubstring, recognized, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecognizeAsync_DarkThemeLine_RecognizedWithConfidence()
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return;
        }

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);

        // 暗色主题：白字黑底。引擎应先反色再进 rec，识别率与浅色路径相当，
        // 且行级置信度（CTC 平均概率）落在合理区间。
        using var frame = RenderLineFrame("dark mode text", dark: true);
        var result = await engine.RecognizeAsync(frame, cts.Token);

        var recognized = string.Join(" ", result.Lines.Select(l => l.Text));
        _out.WriteLine($"Dark theme recognized: '{recognized}'");

        Assert.True(result.LineCount >= 1, "dark line should be detected");
        Assert.Contains("dark mode", recognized, StringComparison.OrdinalIgnoreCase);

        var line = result.Lines[0];
        Assert.NotNull(line.Confidence);
        Assert.InRange(line.Confidence!.Value, 0.5f, 1.0f);
    }

    /// <summary>渲染两行间隔充分的已知文本，用于验证焦点带过滤与 det 裁剪。</summary>
    private static ScreenFrame RenderTwoLineFrame(string top, string bottom, int fontPx = 32, int pad = 20, int lineGap = 160)
    {
        using var probe = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
        using var font = new Font("Segoe UI", fontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        SizeF s1, s2;
        using (var mg = Graphics.FromImage(probe))
        {
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            s1 = mg.MeasureString(top, font);
            s2 = mg.MeasureString(bottom, font);
        }

        int lineH = (int)Math.Ceiling(Math.Max(s1.Height, s2.Height));
        int w = (int)Math.Ceiling(Math.Max(s1.Width, s2.Width)) + pad * 2;
        int h = pad + lineH + lineGap + lineH + pad;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.White);
            using var brush = new SolidBrush(Color.Black);
            g.DrawString(top, font, brush, pad, pad);
            g.DrawString(bottom, font, brush, pad, pad + lineH + lineGap);
        }
        return new ScreenFrame(bmp, new PhysicalRect(100, 100, w, h), MonitorId.Empty);
    }

    /// <summary>渲染多行段落（模拟块选截图），scale 模拟 DPI：1.0=96dpi 基准，1.5=144dpi，2.0=192dpi。
    /// fontPx/lineGapPx 为 96dpi 逻辑像素，内部乘 scale 得物理像素。targetW/targetH 撑到块选首捕的物理帧尺寸，文本块在帧内居中。</summary>
    private static ScreenFrame RenderParagraphFrame(string[] lines, double scale,
        int fontPx = 20, int lineGapPx = 12, int? targetW = null, int? targetH = null)
    {
        int physFontPx = (int)Math.Round(fontPx * scale);
        int lineGap = (int)Math.Round(lineGapPx * scale);

        using var probe = new Bitmap(4, 4, PixelFormat.Format32bppArgb);
        using var font = new Font("Segoe UI", physFontPx, FontStyle.Regular, GraphicsUnit.Pixel);
        using (var mg = Graphics.FromImage(probe))
        {
            mg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        float maxW = 0, lineH = 0;
        using (var mg = Graphics.FromImage(probe))
        {
            foreach (var line in lines)
            {
                var s = mg.MeasureString(line, font);
                maxW = Math.Max(maxW, s.Width);
                lineH = Math.Max(lineH, s.Height);
            }
        }

        int textW = (int)Math.Ceiling(maxW);
        int textH = (int)Math.Ceiling(lineH) * lines.Length + lineGap * (lines.Length - 1);
        int w = Math.Max(targetW ?? textW, textW);
        int h = Math.Max(targetH ?? textH, textH);
        int offsetX = (w - textW) / 2;
        int offsetY = (h - textH) / 2;
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.White);
            using var brush = new SolidBrush(Color.Black);
            for (int i = 0; i < lines.Length; i++)
            {
                g.DrawString(lines[i], font, brush, offsetX, offsetY + (lineH + lineGap) * i);
            }
        }
        return new ScreenFrame(bmp, new PhysicalRect(100, 100, w, h), MonitorId.Empty);
    }

    /// <summary>
    /// DPI 尺度不变性回归：同一逻辑内容在 96dpi 基准（1.0x）与高 DPI 尺度（1.5x/2.0x，
    /// 模拟 144/192 缩放屏的物理渲染 + DpiScale 放大后的截图尺寸）下，
    /// det→rec 全链路识别结果应保持等价（每行文本命中）。
    /// 帧尺寸撑到块选首捕的物理尺寸（1200x720 × scale），确保 det 进入
    /// 「大截图 ≥800 → 长边缩到 800」降采样路径——这正是高 DPI 下降采样倍率
    /// 从 1.5x 涨到 2.25x/3x、Bilinear 欠采样导致笔画混叠的高危路径。
    /// </summary>
    [Theory]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public async Task RecognizeAsync_HighDpiScale_ParagraphRecognitionEquivalent(double scale)
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return;
        }

        var lines = new[]
        {
            "The quick brown fox jumps over the lazy dog near the river bank,",
            "and the dog barks loudly at the fox every single morning while",
            "the river flows quietly under the old wooden bridge by the mill"
        };

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);

        // 基准：96dpi 尺度渲染，帧撑到块选首捕物理尺寸 1200x720
        using var frame96 = RenderParagraphFrame(lines, 1.0, targetW: 1200, targetH: 720);
        var r96 = await engine.RecognizeAsync(frame96, cts.Token);
        var text96 = string.Join("\n", r96.Lines.Select(l => l.Text));
        _out.WriteLine($"[1.0x] frame={frame96.Bitmap.Width}x{frame96.Bitmap.Height} lines={r96.LineCount}");
        _out.WriteLine($"[1.0x] recognized: '{text96}'");

        // 基准本身必须识别正确（否则对比无意义）
        Assert.True(r96.LineCount >= 3, $"baseline should detect 3 lines, got {r96.LineCount}");
        foreach (var expected in new[] { "quick brown fox", "lazy dog", "river bank", "old wooden bridge" })
        {
            Assert.Contains(expected, text96, StringComparison.OrdinalIgnoreCase);
        }

        // 高 DPI 尺度：同内容物理放大（模拟高缩放屏 + DpiScale 放大后的截图）
        using var frameHidpi = RenderParagraphFrame(lines, scale,
            targetW: (int)Math.Round(1200 * scale), targetH: (int)Math.Round(720 * scale));
        _out.WriteLine($"[{scale}x] frame={frameHidpi.Bitmap.Width}x{frameHidpi.Bitmap.Height}");
        var rHi = await engine.RecognizeAsync(frameHidpi, cts.Token);
        var textHi = string.Join("\n", rHi.Lines.Select(l => l.Text));
        _out.WriteLine($"[{scale}x] lines={rHi.LineCount} recognized: '{textHi}'");

        // 尺度不变性：高 DPI 尺度下同样识别出全部关键内容
        Assert.True(rHi.LineCount >= 3, $"high-dpi scale {scale} should detect 3 lines, got {rHi.LineCount}");
        foreach (var expected in new[] { "quick brown fox", "lazy dog", "river bank", "old wooden bridge" })
        {
            Assert.Contains(expected, textHi, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 200%（DPI=192）块选乱码回归：小字（12px 逻辑 → 24px 物理）+ 紧凑行距的真实 UI 场景。
    /// 历史根因：块选首捕经 DpiScale 放大到 2400x1440 后，PreprocessDet 固定 800 长边上限
    /// 造成 3x 降采样（96 DPI 仅 1.5x）；GDI+ Bilinear 缩小无低通预滤波，2px 宽细笔画
    /// 被欠采样采断 → det 框破碎/漂移 → rec 读到"一行半"输出乱码。
    /// 修复：PreprocessDet 缩小改用 HighQualityBicubic（内置盒式预滤波）。
    /// </summary>
    [Fact]
    public async Task RecognizeAsync_HighDpi200_SmallTextCompactLines_NotGarbled()
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return;
        }

        var lines = new[]
        {
            "The quick brown fox jumps over the lazy dog near the river bank today,",
            "and the dog barks loudly at the fox every single morning while the birds",
            "sing sweetly in the tall green trees beside the quiet flowing river stream"
        };

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);

        // 基准 96dpi：12px 逻辑字、紧凑行距（4px）、块选首捕帧 1200x720
        // （det 降采样 1.5x，Bilinear 尚可 → 应正确识别）
        using var frame96 = RenderParagraphFrame(lines, 1.0, fontPx: 12, lineGapPx: 4, targetW: 1200, targetH: 720);
        var r96 = await engine.RecognizeAsync(frame96, cts.Token);
        var text96 = string.Join("\n", r96.Lines.Select(l => l.Text));
        _out.WriteLine($"[96dpi] frame={frame96.Bitmap.Width}x{frame96.Bitmap.Height} lines={r96.LineCount}");
        _out.WriteLine($"[96dpi] recognized: '{text96}'");

        // 200%：同逻辑内容物理放大（24px 物理字、8px 物理行距）、帧 2400x1440
        // （det 降采样 3x——历史 Bug 触发路径）
        using var frame200 = RenderParagraphFrame(lines, 2.0, fontPx: 12, lineGapPx: 4, targetW: 2400, targetH: 1440);
        var r200 = await engine.RecognizeAsync(frame200, cts.Token);
        var text200 = string.Join("\n", r200.Lines.Select(l => l.Text));
        _out.WriteLine($"[200%] frame={frame200.Bitmap.Width}x{frame200.Bitmap.Height} lines={r200.LineCount}");
        _out.WriteLine($"[200%] recognized: '{text200}'");

        var keywords = new[] { "quick brown fox", "lazy dog", "river bank", "barks loudly" };

        // 尺度不变性：200% 下小字紧凑行距同样应识别出全部关键内容（无乱码/丢行）
        Assert.True(r200.LineCount >= 3, $"200% should detect 3 lines, got {r200.LineCount}");
        foreach (var expected in keywords)
        {
            Assert.Contains(expected, text200, StringComparison.OrdinalIgnoreCase);
        }

        // 参考基准（96dpi 本身应正确；若基准本身识别失败则测试环境异常，单独报告）
        if (r96.LineCount < 3 || keywords.Any(k => !text96.Contains(k, StringComparison.OrdinalIgnoreCase)))
        {
            _out.WriteLine("WARN: 96dpi baseline itself imperfect (font too small for det) — see diagnostics");
        }
    }

    /// <summary>
    /// 高 DPI 性能诊断：同一逻辑内容在 96dpi 与 200% 物理尺度下各阶段耗时对比。
    /// det 面积随降采样比下限放大（性能主损失源），rec 输入宽度反而减半（变快）。
    /// 输出供 PreprocessDet 降采样比调优（正确性 vs det 耗时）参考。
    /// </summary>
    [Fact]
    public async Task RecognizeAsync_HighDpi200_PerfDiagnostics()
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return;
        }

        var lines = new[]
        {
            "The quick brown fox jumps over the lazy dog near the river bank today,",
            "and the dog barks loudly at the fox every single morning while the birds",
            "sing sweetly in the tall green trees beside the quiet flowing river stream"
        };

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);

        // 每轮用独立帧实例（det/rec 缓存按 Bitmap 引用判断，同实例第二轮会全命中返回 0 耗时）
        using var warm96 = RenderParagraphFrame(lines, 1.0, fontPx: 12, lineGapPx: 4, targetW: 1200, targetH: 720);
        _ = await engine.RecognizeAsync(warm96, cts.Token);
        using var frame96 = RenderParagraphFrame(lines, 1.0, fontPx: 12, lineGapPx: 4, targetW: 1200, targetH: 720);
        var r96 = await engine.RecognizeAsync(frame96, cts.Token);

        using var warm200 = RenderParagraphFrame(lines, 2.0, fontPx: 12, lineGapPx: 4, targetW: 2400, targetH: 1440);
        _ = await engine.RecognizeAsync(warm200, cts.Token);
        using var frame200 = RenderParagraphFrame(lines, 2.0, fontPx: 12, lineGapPx: 4, targetW: 2400, targetH: 1440);
        var r200 = await engine.RecognizeAsync(frame200, cts.Token);

        _out.WriteLine($"[96dpi] frame=1200x720 det={r96.Timings.Detector.TotalMilliseconds:F0}ms " +
            $"cls={r96.Timings.Classifier.TotalMilliseconds:F0}ms rec={r96.Timings.Recognizer.TotalMilliseconds:F0}ms " +
            $"pre={r96.Timings.Preprocess.TotalMilliseconds:F0}ms post={r96.Timings.Postprocess.TotalMilliseconds:F0}ms lines={r96.LineCount}");
        _out.WriteLine($"[200%] frame=2400x1440 det={r200.Timings.Detector.TotalMilliseconds:F0}ms " +
            $"cls={r200.Timings.Classifier.TotalMilliseconds:F0}ms rec={r200.Timings.Recognizer.TotalMilliseconds:F0}ms " +
            $"pre={r200.Timings.Preprocess.TotalMilliseconds:F0}ms post={r200.Timings.Postprocess.TotalMilliseconds:F0}ms lines={r200.LineCount}");

        Assert.Equal(3, r96.LineCount);
        Assert.Equal(3, r200.LineCount);
    }

    [Fact]
    public async Task RecognizeAsync_FocusBand_OnlyBandedLine_AndDetCacheHitsOnSameCrop()
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return;
        }

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);

        // 两行相距 160px：帧高 ~286，上半帧带（高 143）+ 裁剪边距 20% 帧高（57）= 200，
        // 第二行起点 ~223 完全落在裁剪区外。
        using var frame = RenderTwoLineFrame("alpha beta", "gamma delta");
        var topBand = new PhysicalRect(frame.Region.X, frame.Region.Y,
            frame.Region.Width, frame.Region.Height / 2);
        var bottomBand = new PhysicalRect(frame.Region.X, frame.Region.Y + frame.Region.Height / 2,
            frame.Region.Width, frame.Region.Height - frame.Region.Height / 2);

        var r1 = await engine.RecognizeAsync(frame, topBand, cts.Token);
        var text1 = string.Join(" ", r1.Lines.Select(l => l.Text));
        _out.WriteLine($"TopBand: '{text1}' (lines={r1.LineCount}, det={r1.Timings.Detector.TotalMilliseconds:F0}ms)");
        Assert.Equal(1, r1.LineCount);
        Assert.Contains("alpha beta", text1, StringComparison.OrdinalIgnoreCase);

        // 换到下半帧带：裁剪区不包含于首次裁剪 → 重跑 det，且只能看到第二行
        var r2 = await engine.RecognizeAsync(frame, bottomBand, cts.Token);
        var text2 = string.Join(" ", r2.Lines.Select(l => l.Text));
        _out.WriteLine($"BottomBand: '{text2}' (lines={r2.LineCount})");
        Assert.Equal(1, r2.LineCount);
        Assert.Contains("gamma delta", text2, StringComparison.OrdinalIgnoreCase);

        // 紧接重复同一下半帧带：det 缓存单槽（r2 已覆盖 r1 的槽），
        // 本次与 r2 裁剪区一致 → 缓存命中，det 推理被跳过。
        // 用 LastDetCacheHit 确定性断言（耗时比较在并行测试负载下会偶发翻转）
        var r2b = await engine.RecognizeAsync(frame, bottomBand, cts.Token);
        _out.WriteLine($"BottomBand again: detCacheHit={engine.LastDetCacheHit} det={r2b.Timings.Detector.TotalMilliseconds:F0}ms");
        Assert.Equal(1, r2b.LineCount);
        Assert.True(engine.LastDetCacheHit, "det cache should hit on the immediately preceding identical crop");

        // 回到上半帧带：单槽缓存已被 r2 占用（历史缺陷暴露：旧断言依赖 r1 槽仍在 +
        // det 耗时偶然波动，r3 从未真正命中缓存）。此处验证重跑结果与 r1 一致
        var r3 = await engine.RecognizeAsync(frame, topBand, cts.Token);
        _out.WriteLine($"TopBand again: det={r3.Timings.Detector.TotalMilliseconds:F0}ms");
        Assert.Equal(1, r3.LineCount);
        Assert.Contains("alpha beta", string.Join(" ", r3.Lines.Select(l => l.Text)), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecognizeAsync_SameFrameWiderBand_RecLineCacheReusesRecognizedLines()
    {
        if (!ModelsPresent)
        {
            _out.WriteLine($"SKIP: models not present under {ModelsDir}");
            return;
        }

        using var engine = CreateEngine();
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await engine.WarmUpAsync(cts.Token);

        using var frame = RenderTwoLineFrame("alpha beta", "gamma delta");
        var topBand = new PhysicalRect(frame.Region.X, frame.Region.Y,
            frame.Region.Width, frame.Region.Height / 2);

        // 首识只带上半带：第一行被 rec 并写入行级缓存
        var r1 = await engine.RecognizeAsync(frame, topBand, cts.Token);
        Assert.Equal(1, r1.LineCount);
        Assert.Equal(0, engine.LastRecCacheHits);

        // 无带重识（模拟块生长后全带重扫）：det 重跑全帧，但第一行 box 不变 →
        // 行级缓存命中，只对第二行跑 rec
        var r2 = await engine.RecognizeAsync(frame, null, cts.Token);
        var text2 = string.Join(" ", r2.Lines.Select(l => l.Text));
        _out.WriteLine($"WiderBand: '{text2}' (lines={r2.LineCount}, recHits={engine.LastRecCacheHits}, rec={r2.Timings.Recognizer.TotalMilliseconds:F0}ms)");
        _out.WriteLine($"Box r1[0]={r1.Lines[0].Box} r2[0]={r2.Lines[0].Box}");
        Assert.Equal(2, r2.LineCount);
        Assert.True(engine.LastRecCacheHits >= 1, "first line should hit the same-frame rec line cache");
        Assert.Contains("alpha beta", text2, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("gamma delta", text2, StringComparison.OrdinalIgnoreCase);

        // 再次同帧重识：两行全部命中缓存 → rec 推理被跳过，词框/文本与首识一致。
        // recHits==2 已是缓存命中的确定性断言（耗时比较在并行负载下偶发翻转，弃用）
        var r3 = await engine.RecognizeAsync(frame, null, cts.Token);
        _out.WriteLine($"Again: recHits={engine.LastRecCacheHits}, rec={r3.Timings.Recognizer.TotalMilliseconds:F0}ms");
        Assert.Equal(2, r3.LineCount);
        Assert.Equal(2, engine.LastRecCacheHits);
        var text3 = string.Join(" ", r3.Lines.Select(l => l.Text));
        Assert.Equal(text2, text3);
        Assert.All(r3.Lines, l => Assert.True(l.Words.Count > 0, "cached lines must carry word boxes"));
    }
}
