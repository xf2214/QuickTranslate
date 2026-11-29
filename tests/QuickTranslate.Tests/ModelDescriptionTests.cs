using System.Text.Json;
using System.Windows.Controls;
using QuickTranslate.App.Windows;
using QuickTranslate.Benchmarks;
using Xunit;

namespace QuickTranslate.Tests;

public sealed class ModelDescriptionTests
{
    [Theory]
    [InlineData("""{"det":{"version":"det-a"},"rec":{"version":"rec-b"},"ppocr_version":"legacy"}""", "det: det-a, rec: rec-b")]
    [InlineData("""{"ppocr_version":"legacy"}""", "legacy")]
    [InlineData("""{"det":{"version":"det-a"}}""", "det: det-a, rec: unknown")]
    [InlineData("""{}""", "unknown")]
    public void BenchmarkReadsModelVersionsFromManifest(string json, string expected)
    {
        using var manifest = JsonDocument.Parse(json);
        Assert.Equal(expected, EnvReport.GetModelVersion(manifest.RootElement));
    }

    [Fact]
    public Task AboutWindowIdentifiesSmallModelsAndAvailableAcceleration()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var window = new AboutWindow();
                try
                {
                    var ocr = ((TextBlock)window.FindName("OcrInfoLabel")).Text;
                    Assert.Contains("PP-OCRv6 Small", ocr);
                    Assert.Contains("CPU", ocr);
                    Assert.Contains("DirectML", ocr);
                    var dictionary = ((TextBlock)window.FindName("DictionaryInfoLabel")).Text;
                    Assert.Contains("用户自定义词典", dictionary);
                    Assert.Contains("ECDICT-lite", dictionary);
                    Assert.Contains("在线翻译", dictionary);
                }
                finally { window.Close(); }
                completed.SetResult();
            }
            catch (Exception ex) { completed.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completed.Task;
    }
}
