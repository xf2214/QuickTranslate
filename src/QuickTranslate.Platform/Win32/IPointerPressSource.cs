using QuickTranslate.Core.Geometry;

namespace QuickTranslate.Platform.Win32;

/// <summary>Observes desktop button presses in physical screen coordinates.</summary>
public interface IPointerPressSource
{
    event Action<PhysicalPoint> PointerPressed;
}
