using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using QuickTranslate.App.Windows;
using System.Globalization;
using System.Threading;
using QuickTranslate.App.Services;
using QuickTranslate.Core.Selection;
using Xunit;

namespace QuickTranslate.Tests.App;

/// <summary>
/// 弹窗"按钮显示不全"回归：估算器给出的高度必须 ≥ 真实渲染所需高度。
/// 用 STA 线程实例化真实窗口、灌入内容后测量 RootBorder 的期望高度，
/// 与 EstimateBlockPopupSize 的输出对比——估算偏低即为裁切根因的量化证据。
/// </summary>
public class PopupFitRegressionTests
{
    private static void RunOnSta(Action action)
    {
        Exception? error = null;
        var passed = false;
        var thread = new Thread(() =>
        {
            try
            {
                action();
                passed = true;
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (error != null)
        {
            throw new Xunit.Sdk.XunitException($"STA thread exception: {error.Message}", error);
        }
        Assert.True(passed);
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(24, 1, false)]
    [InlineData(24, 1, true)]
    [InlineData(24, 40, false)]
    public void CompactSourceCollapse_RestoresTranslationViewport(int sourceLines, int translatedLines, bool streaming)
    {
        RunOnSta(() =>
        {
            var window = new BlockPopupWindow { Left = -30000, Top = -30000 };
            try
            {
                var source = string.Join("\n", Enumerable.Repeat("An original line.", sourceLines));
                var text = string.Join("\n", Enumerable.Repeat("这是译文。", translatedLines));
                window.ApplyDisplayMode(false);
                window.ResetContent(source);
                window.UpdateHeader(sourceLines);
                window.AppendChunk(text);
                if (!streaming) window.MarkStreamCompleted();
                void Resize()
                {
                    (window.Width, window.Height) = PopupSizeEstimator.EstimateBlockPopupSize(
                        source, window.DisplayText, 1920, 1080, false, window.IsSourceExpanded);
                }
                void Pump() => window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                Resize();
                window.SourceExpansionChanged += (_, _) => Resize();
                window.Show();
                Pump();
                var scroll = window.TranslationScroll;
                var label = window.TranslationText;
                var initial = scroll.ViewportHeight;
                var offset = scroll.VerticalOffset;
                for (int i = 0; i < 2; i++)
                {
                    window.ToggleSourceExpansion();
                    Pump();
                    Assert.True(window.SourceScroll.IsVisible);
                    window.ToggleSourceExpansion();
                    Pump();
                    Assert.False(window.SourceScroll.IsVisible);
                    Assert.True(label.IsVisible);
                    Assert.Equal(text, window.DisplayText);
                    var rendered = string.Concat(label.Inlines.OfType<Run>().Select(run => run.Text));
                    Assert.Equal(streaming ? text + PopupChrome.StreamingCursor : text, rendered);
                    Assert.True(scroll.ViewportHeight >= 24, $"height={scroll.ViewportHeight}, initial={initial}");
                    Assert.Equal(initial, scroll.ViewportHeight);
                    Assert.Equal(offset, scroll.VerticalOffset);
                    var y = label.TranslatePoint(new Point(), scroll).Y;
                    Assert.True(y <= 0 && y + label.ActualHeight >= 24, $"y={y} label={label.ActualHeight}");
                }
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void StreamingTimerFlushesPendingTextOnLiveDispatcher()
    {
        RunOnSta(() =>
        {
            var window = new BlockPopupWindow { ShowActivated = false, ShowInTaskbar = false,
                Left = -30000, Top = -30000, Width = 400, Height = 220 };
            var frame = new System.Windows.Threading.DispatcherFrame();
            var timeout = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timeout.Tick += (_, _) => frame.Continue = false;
            try
            {
                window.Show();
                window.ResetContent();
                window.AppendChunk("first");
                window.ContentGrew += (_, _) => frame.Continue = false;
                window.AppendChunk(" draft");
                window.AppendChunk(" done");
                timeout.Start();
                System.Windows.Threading.Dispatcher.PushFrame(frame);
                Assert.Equal("first draft done", window.DisplayText);
            }
            finally
            {
                timeout.Stop();
                window.Close();
            }
        });
    }

    [Fact]
    public void StreamingRendersFirstChunkImmediatelyAndFlushesWithoutCrossingRequests()
    {
        RunOnSta(() =>
        {
            var window = new BlockPopupWindow { ShowActivated = false, ShowInTaskbar = false };
            try
            {
                window.ResetContent();
                int updates = 0;
                window.ContentGrew += (_, _) => updates++;
                window.AppendChunk("首");
                Assert.Equal("首", window.DisplayText);
                window.AppendChunk("段");
                window.AppendChunk("。");
                Assert.Equal(1, updates);
                Assert.Equal("首段。", window.FullText);
                window.MarkStreamCompleted();
                Assert.Equal("首段。", window.DisplayText);
                Assert.Equal(2, updates);
                window.ResetContent();
                window.AppendChunk("old");
                window.AppendChunk(" tail");
                window.ResetContent();
                window.AppendChunk("new");
                window.MarkStreamCompleted();
                Assert.Equal("new", window.DisplayText);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void BlockPopup_EstimatedHeight_CoversRealRenderedHeight(bool detailed, bool sourceExpanded)
    {
        RunOnSta(() =>
        {
            var window = new QuickTranslate.App.Windows.BlockPopupWindow();
            try
            {
                const double widthDip = 440;
                window.ApplyDisplayMode(detailed);
                window.ResetContent("The quick brown fox jumps over the lazy dog. " +
                                    "Pack my box with five dozen liquor jugs.");
                if (sourceExpanded)
                {
                    window.ToggleSourceExpansion();
                }
                var translation =
                    "这是一段用于回归验证的中文译文，长度足够触发多行折行，" +
                    "用来检验估算器的行高常数是否与 XAML 实际值同步。\n" +
                    "Second paragraph with some english words to mix scripts.\n" +
                    "第三段落，继续填充行数直到接近滚动上限之前的自然高度。";
                window.AppendChunk(translation);
                window.MarkStreamCompleted();

                // 以固定宽度做两遍测量（先给约束让 TextBlock 完成一次排版，再取期望尺寸）
                window.RootBorder.Measure(new System.Windows.Size(widthDip, double.PositiveInfinity));
                window.RootBorder.Measure(new System.Windows.Size(widthDip, double.PositiveInfinity));
                double desiredHeight = window.RootBorder.DesiredSize.Height;

                var (estW, estH) = PopupSizeEstimator.EstimateBlockPopupSize(
                    "The quick brown fox jumps over the lazy dog. Pack my box with five dozen liquor jugs.",
                    translation,
                    1920, 1080,
                    detailed, sourceExpanded);

                // 允许 2px 的测量/取整噪声；低于此即视为会裁掉底部按钮区
                Assert.True(
                    estH >= desiredHeight - 2,
                    $"[detailed={detailed} expanded={sourceExpanded}] 估算高度 {estH} < 真实渲染需求 {desiredHeight:0.##}（差 {desiredHeight - estH:0.##}px），底部按钮将被推出窗口");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WordPopup_MetaAllowance_CoversRealRenderedHeight(bool detailed)
    {
        RunOnSta(() =>
        {
            var window = new QuickTranslate.App.Windows.WordPopupWindow();
            try
            {
                window.ApplyDisplayMode(detailed);
                var sel = new QuickTranslate.Core.Selection.SelectionResult(
                    "significant", null,
                    new QuickTranslate.Core.Geometry.PhysicalRect(100, 100, 120, 30),
                    QuickTranslate.Core.Selection.SelectionKind.Word, 0.99f, Guid.NewGuid());
                var trans = new QuickTranslate.Core.Translation.TranslationResult(
                    "significant", "significant",
                    "adj. 重要的；有意义的\nadv. 显著地\n值得注意的释义补充以触发多行折行效果",
                    "zh-CN", false, false, false);
                window.Width = 340;
                window.ApplyContent(sel, trans);

                double desired = window.MeasureDesiredContentHeight();
                var (estW, estH) = PopupSizeEstimator.EstimateWordPopupSize(
                    "significant", trans.TargetText, 1920, 1080,
                    metaVisible: detailed);

                // 详细模式必须计入元信息行余量：估算高度 ≥ 真实渲染需求（2px 噪声容差）
                Assert.True(
                    estH >= desired - 2,
                    $"[detailed={detailed}] 词弹窗估算 {estH} < 真实需求 {desired:0.##}（差 {desired - estH:0.##}px），底部按钮将被裁切");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BlockPopup_ExpandsScrollableOriginal_AndKeepsFooterReachable(bool detailed)
    {
        RunOnSta(() =>
        {
            var window = new BlockPopupWindow();
            try
            {
                var sourceLines = Enumerable.Range(1, 24).Select(line => $"Original line {line}.");
                window.ApplyDisplayMode(detailed);
                window.ResetContent(string.Join('\n', sourceLines));

                var preview = (TextBlock)window.FindName("SourcePreview");
                var sourceToggle = (ToggleButton)window.FindName("SourceToggle");
                var sourceScroll = (ScrollViewer)window.FindName("SourceScroll");
                var sourceText = (TextBlock)window.FindName("SourceText");
                var lineCount = (TextBlock)window.FindName("SourceLineCount");
                var copy = (Button)window.FindName("CopyButton");
                var translation = (TextBlock)window.FindName("TranslationText");
                var streaming = (Border)window.FindName("StreamingBadge");

                Assert.True(sourceToggle.Focusable);
                Assert.Equal(detailed ? Visibility.Visible : Visibility.Collapsed, preview.Visibility);
                Assert.Equal(Visibility.Collapsed, sourceScroll.Visibility);
                Assert.Equal(Visibility.Collapsed, lineCount.Visibility);
                Assert.False(copy.IsEnabled);
                Assert.Equal("正在翻译…", translation.Text);

                window.UpdateHeader(24);
                window.AppendChunk("第一行。");
                window.AppendChunk("\n第二行。");
                Assert.True(copy.IsEnabled);
                Assert.Equal(detailed ? Visibility.Visible : Visibility.Collapsed, streaming.Visibility);
                var expectedRuns = detailed
                    ? new[] { window.DisplayText }
                    : new[] { window.DisplayText, PopupChrome.StreamingCursor };
                Assert.Equal(expectedRuns, translation.Inlines.OfType<Run>().Select(run => run.Text));
                window.ToggleSourceExpansion();

                var size = new Size(400, 300);
                window.RootBorder.Measure(size);
                window.RootBorder.Arrange(new Rect(size));
                window.RootBorder.UpdateLayout();
                Assert.True(sourceToggle.IsChecked == true);
                Assert.Equal(Visibility.Collapsed, preview.Visibility);
                Assert.Equal(Visibility.Visible, sourceScroll.Visibility);
                Assert.True(sourceScroll.ScrollableHeight > 0);
                Assert.EndsWith("Original line 24.", sourceText.Text, StringComparison.Ordinal);
                Assert.Equal("24 行", lineCount.Text);
                var copyBottom = copy.TranslatePoint(new Point(0, copy.ActualHeight), window.RootBorder).Y;
                Assert.InRange(copyBottom, 1, size.Height);

                window.MarkStreamCompleted();
                Assert.Equal("第一行。\n第二行。", translation.Text);
                Assert.Single(translation.Inlines);
                Assert.Equal(Visibility.Collapsed, streaming.Visibility);
                window.ResetContent();
                window.ShowError("网络不可用");
                window.MarkStreamCompleted();
                Assert.False(sourceToggle.IsChecked == true);
                Assert.Equal(Visibility.Collapsed, sourceScroll.Visibility);
                Assert.Equal("网络不可用", translation.Text);
                Assert.False(copy.IsEnabled);
            }
            finally
            {
                window.Close();
            }
        });
    }

}
