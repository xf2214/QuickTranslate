using QuickTranslate.Core.Geometry;

namespace QuickTranslate.Core.Abstractions;

public interface ICursorService
{
    PhysicalPoint GetPhysicalCursorPos() => GetPhysicalCursorPos(out _);

    PhysicalPoint GetPhysicalCursorPos(out MonitorId monitorId);
}
