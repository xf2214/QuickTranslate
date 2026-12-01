using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Core.Abstractions;

public interface IBlockPopupService
{
    event EventHandler<Guid>? Dismissed
    {
        add { }
        remove { }
    }

    void HideAll();
    void Show(BlockSelectionResult blockSelection, TranslationResult translation, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY);
    void ShowError(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string shortMessage, Guid operationId);
    void MarkStreamCompleted();
    void ShowStreamingStart(BlockSelectionResult blockSelection, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY) { }
    void AppendChunk(string delta) { }
}
