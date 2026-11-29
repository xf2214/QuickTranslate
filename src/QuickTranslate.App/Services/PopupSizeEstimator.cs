namespace QuickTranslate.App.Services;

/// <summary>
/// 弹窗尺寸估算：按文本内容（区分 CJK/ASCII 字宽）估算词/块弹窗的 DIP 尺寸，
/// 并钳制到显示器工作区的安全范围。替代旧的固定 320x150 / 440x480——
/// 短译文不再被拉伸出大片空白，长译文不再被裁剪。
/// </summary>
public static class PopupSizeEstimator
{
    // Word 弹窗基准（DIP，96dpi）
    private const int WordMinW = 300;
    private const int WordMaxW = 480;
    private const double WordBodyFont = 14;
    private const double WordHeaderFont = 22;
    private const double WordHorizPadding = 40;     // 卡片边距、边框及滚动条余量
    private const double WordVertChrome = 106;      // header（单行）+ margins + buttons + padding
    private const double WordLineHeight = 28;       // 正文行高与释义行上下边距
    private const double WordHeaderLineHeight = 26;
    private const int WordHeaderMaxLines = 3;       // 与 XAML WordHeader MaxHeight 一致
    private const double WordMetaAllowance = 22;    // 详细模式元信息行(MetaRow)高度含底边距

    // 块弹窗按卡片边距、标题、原文区和页脚分别预留空间。
    private const int BlockMinW = 340;
    private const int BlockMaxW = 640;
    private const double BlockBodyFont = 15;
    private const double BlockBaseChrome = 80;
    private const double BlockTitleHeight = 30;
    private const double BlockLineHeight = 24;
    private const double BlockSourceFont = 12;
    private const double BlockSourceLineHeight = 18;
    private const double BlockSourceHeaderHeight = 41;
    private const double BlockSourceContentPadding = 8;
    private const double BlockSourcePreviewHeight = 36;
    private const double BlockSourceExpandedHeight = 120;
    private const int BlockInnerPadTotal = 42;
    private const int BlockSourceHorizontalPadding = 22;
    private const int BlockSelMargin = 12;

    /// <summary>估算字符串显示宽度（DIP）：CJK≈字号，ASCII/半角≈0.58*字号。忽略换行符。</summary>
    public static double EstimateTextWidth(string? text, double fontPx)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double w = 0;
        foreach (var c in text)
        {
            if (c is '\n' or '\r') continue;
            var isWide = c >= 0x2E80 && c <= 0x9FFF ||   // CJK 部首/汉字
                         c >= 0xAC00 && c <= 0xD7AF ||    // 谚文
                         c >= 0xF900 && c <= 0xFAFF ||    // CJK 兼容
                         c >= 0xFF01 && c <= 0xFF60 ||    // 全角标点
                         c >= 0x3000 && c <= 0x303F;      // CJK 标点
            w += isWide ? fontPx : fontPx * 0.58;
        }
        return w;
    }

    /// <summary>文本中最宽一行的显示宽度（含显式换行的多行内容按行取最大值）。</summary>
    private static double EstimateMaxLineWidth(string? text, double fontPx)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        double max = 0;
        foreach (var line in text.Split('\n'))
        {
            var w = EstimateTextWidth(line.TrimEnd('\r'), fontPx);
            if (w > max) max = w;
        }
        return max;
    }

    /// <summary>显示行数：按显式换行分段，每段再按可用宽度折算换行后的行数（空段至少 1 行）。</summary>
    private static int CountDisplayLines(string? text, double fontPx, double innerWidth)
    {
        if (string.IsNullOrEmpty(text)) return 1;
        int total = 0;
        foreach (var line in text.Split('\n'))
        {
            var w = EstimateTextWidth(line.TrimEnd('\r'), fontPx);
            total += w <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(w / Math.Max(1, innerWidth)));
        }
        return Math.Max(1, total);
    }

    /// <summary>词弹窗尺寸：宽度取 min(单词宽度, 上限)，译文过长换行；高度随行数增长并钳制工作区。
    /// metaVisible 为详细模式预留高度。窗口展示时使用实际测量高度。</summary>
    public static (int Width, int Height) EstimateWordPopupSize(
        string? header, string? body, double workAreaWidth, double workAreaHeight,
        bool metaVisible = false)
    {
        var maxW = (int)Math.Min(WordMaxW, Math.Max(WordMinW, workAreaWidth * 0.5));
        var minW = (int)Math.Min(WordMinW, maxW);

        var headerW = EstimateTextWidth(header, WordHeaderFont);
        // 词典释义等多行内容：宽度只看最宽一行，避免短行多行被拉满宽
        var bodyMaxLineW = EstimateMaxLineWidth(body, WordBodyFont);

        // 宽度：能让最宽一行放下就放（封顶 maxW）；否则加宽到能 2~3 行放下
        int width;
        if (bodyMaxLineW + WordHorizPadding <= minW)
        {
            width = minW;
        }
        else if (bodyMaxLineW + WordHorizPadding <= maxW)
        {
            // 单行可容纳：宽度跟随内容 + 少量余量
            width = (int)Math.Ceiling(Math.Max(headerW, bodyMaxLineW) + WordHorizPadding + 12);
            width = Math.Clamp(width, minW, maxW);
        }
        else
        {
            width = maxW;
        }

        var effInner = width - WordHorizPadding;
        var lines = CountDisplayLines(body, WordBodyFont, effInner);
        var height = (int)Math.Ceiling(WordVertChrome + (metaVisible ? WordMetaAllowance : 0) + lines * WordLineHeight);

        // 选中文本是一整句时标题会换行（最多 WordHeaderMaxLines 行）：首行已含在 VertChrome 里，补算额外行
        var headerLines = Math.Min(WordHeaderMaxLines, CountDisplayLines(header, WordHeaderFont, effInner));
        height += (int)Math.Ceiling((headerLines - 1) * WordHeaderLineHeight);

        var maxH = (int)Math.Max(140, workAreaHeight * 0.45);
        height = Math.Clamp(height, 110, maxH);
        return (width, height);
    }

    /// <summary>按正文、原文和显示样式估算块弹窗尺寸，受当前显示器工作区限制。</summary>
    public static (int Width, int Height) EstimateBlockPopupSize(
        string? sourceText, string? translationText, double workAreaWidth, double workAreaHeight,
        bool detailed = true, bool sourceExpanded = false)
    {
        var maxW = (int)Math.Min(BlockMaxW, Math.Max(BlockMinW, workAreaWidth * 0.6));
        var minW = Math.Min(BlockMinW, maxW);

        // 内容自适应宽度：短译文不再拉满宽，参照词弹窗的自适应策略，按自然宽选档
        // 自然宽取译文与源文中最宽一行的最大值，避免短内容被拉出大片空白
        var bodyNaturalW = EstimateMaxLineWidth(translationText, BlockBodyFont);
        var srcNaturalW = string.IsNullOrWhiteSpace(sourceText) ? 0 : EstimateMaxLineWidth(sourceText, BlockSourceFont);
        var natural = Math.Max(bodyNaturalW, srcNaturalW);

        int width;
        if (natural + BlockInnerPadTotal <= minW)
        {
            width = minW;
        }
        else if (natural + BlockInnerPadTotal <= maxW)
        {
            // 自然宽可容纳：宽度跟随内容 + 余量，向下取整后钳制到界内
            width = Math.Clamp((int)Math.Ceiling(natural) + BlockInnerPadTotal + BlockSelMargin, minW, maxW);
        }
        else
        {
            width = maxW;
        }

        var innerW = width - BlockInnerPadTotal;
        var sourceHeight = 0.0;
        if (!string.IsNullOrWhiteSpace(sourceText))
        {
            sourceHeight = BlockSourceHeaderHeight;
            if (detailed || sourceExpanded)
            {
                double sourceWidth = innerW - BlockSourceHorizontalPadding;
                double textHeight = CountDisplayLines(sourceText, BlockSourceFont, sourceWidth) * BlockSourceLineHeight;
                double cap = sourceExpanded ? BlockSourceExpandedHeight : BlockSourcePreviewHeight;
                sourceHeight += Math.Min(textHeight, cap) + BlockSourceContentPadding;
            }
        }

        var titleHeight = detailed ? BlockTitleHeight : 0;
        var bodyLines = CountDisplayLines(translationText, BlockBodyFont, innerW);
        var height = (int)Math.Ceiling(BlockBaseChrome + titleHeight + sourceHeight + bodyLines * BlockLineHeight);
        var maxHeight = (int)Math.Clamp(workAreaHeight * 0.60, 110, 600);
        height = Math.Clamp(height, 110, maxHeight);
        return (width, height);
    }
}
