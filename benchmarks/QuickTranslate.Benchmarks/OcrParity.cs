using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Cache;
using QuickTranslate.Infrastructure.Ocr;

namespace QuickTranslate.Benchmarks;

// Compare two builds on the same Windows machine. Only synthetic inputs, no desktop capture.
internal static class OcrParity
{
    private sealed class Assets(string root) : IAppDataProvider
    {
        public string GetAppDataDirectory() => Path.Combine(root, "assets", "dictionaries");
        public string GetLogDirectory() => throw new NotSupportedException();
    }

    internal static async Task RunAsync(string root)
    {
        var assets = new Assets(root);
        var dictionary = new EcdictLiteDictionary(assets, NullLogger<EcdictLiteDictionary>.Instance);
        if (dictionary.Count == 0) throw new InvalidOperationException("Missing test dictionary");
        using var engine = new PaddleOcrV6Engine(Options.Create(new AppSettings { UseHardwareAcceleration = false }),
            assets, NullLogger<PaddleOcrV6Engine>.Instance, dictionary.ContainsWord);
        await engine.WarmUpAsync();
        var words = new WordSelector(new DefaultWordBoxResolver());
        var blocks = new DefaultBlockSelector();
        foreach (int scale in new[] { 100, 125, 150, 200 })
        foreach (bool dark in new[] { false, true })
        foreach (string face in new[] { "Segoe UI", "Consolas" })
        foreach (int size in new[] { 12, 17 })
        {
            int Px(int n) => n * scale / 100;
            using var frame = Draw(face, Px(size), dark, Px(780), Px(186));
            var point = new PhysicalPoint(Px(48), Px(18) + Px(size) / 2);
            foreach (var mode in new[] { "word", "block", "rectangle" })
            {
                var result = mode switch
                {
                    "word" => await engine.RecognizeWordAsync(frame, point, new PhysicalRect(0, 0, Px(780), Px(55))),
                    "block" => await engine.RecognizeAsync(frame, frame.Region),
                    _ => await engine.RecognizeSelectionAsync(frame)
                };
                var word = words.SelectWord(result, point);
                var block = blocks.SelectBlock(result, point);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Lines = result.Lines.Select(l => new { l.Text, l.Box,
                        Words = l.Words.Select(w => new { w.Text, w.Box, w.Subwords }) }),
                    word.Text, word.Box, word.NoTextFound, block.BlockText, block.UnionBox, block.NoBlockFound
                });
                Console.WriteLine($"{scale},{dark},{face},{size},{mode},{result.LineCount},{word.Text == "Screen"},{Convert.ToHexString(SHA256.HashData(bytes))}");
            }
        }
    }

    private static ScreenFrame Draw(string face, int size, bool dark, int width, int height)
    {
        var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bitmap);
        using var font = new Font(face, size, GraphicsUnit.Pixel);
        g.Clear(dark ? Color.FromArgb(35, 36, 40) : Color.White);
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        string[] lines = ["Screen sample with different line lengths and spacing.", "Short tail.",
            "ReadFileAsync(path, 123);  user_name", "中英文 QuickTranslate 1.4", "End."];
        for (int i = 0; i < lines.Length; i++)
            g.DrawString(lines[i], font, dark ? Brushes.White : Brushes.Black, width / 26, height / 10 + i * height / 6);
        return new ScreenFrame(bitmap, new PhysicalRect(0, 0, width, height), MonitorId.Empty);
    }
}
