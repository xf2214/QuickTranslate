using QuickTranslate.Core.Ocr;

namespace QuickTranslate.App.Coordination;

internal static class OcrFailureMessage
{
    internal static string ForCode(OcrErrorCode code) => code switch
    {
        OcrErrorCode.ModelLoadFailed => "OCR 模型加载失败，请检查模型文件或重新解压发布包后重启。",
        OcrErrorCode.InferenceFailed => "OCR 识别失败，请重试",
        _ => "OCR 处理失败"
    };
}
