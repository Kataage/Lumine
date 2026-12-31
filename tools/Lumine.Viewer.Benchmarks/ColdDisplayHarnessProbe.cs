using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls;

namespace Lumine.Viewer.Benchmarks;

// Reflection API only exists in the isolated source overlay. Exact
// delivered source and trace-off arms execute the same harness without
// loading the diagnostic companion.
internal sealed class ColdDisplayHarnessProbe
{
    private readonly ThumbnailViewerControl _viewer;
    private readonly FrozenBurstResidency _resident;
    private readonly MethodInfo _geometry;
    private readonly MethodInfo _events;

    internal ColdDisplayHarnessProbe(ThumbnailViewerControl viewer, ViewerSession session, bool draw)
    {
        _viewer = viewer;
        _resident = new FrozenBurstResidency(viewer, session);
        var type = typeof(ThumbnailViewerControl);
        _geometry = type.GetMethod("SnapshotColdDisplayGeometryForDiagnostics")
            ?? throw new InvalidOperationException("Diagnostic geometry API unavailable.");
        _events = type.GetMethod("SnapshotColdDisplayEventsForDiagnostics")
            ?? throw new InvalidOperationException("Diagnostic event API unavailable.");
        var enable = type.GetMethod("EnableColdDisplayProbeForDiagnostics")
            ?? throw new InvalidOperationException("Diagnostic enable API unavailable.");
        enable.Invoke(viewer, [draw]);
    }

    internal object Sample(Window root)
    {
        var begin = Stopwatch.GetTimestamp();
        var geometry = _geometry.Invoke(_viewer, [root])
            ?? throw new InvalidOperationException("Missing diagnostic geometry.");
        var resident = _resident.Snapshot();
        var diag = _viewer.Diagnostics;
        return new
        {
            BeginTicks = begin, EndTicks = Stopwatch.GetTimestamp(), Geometry = geometry,
            Residents = resident, diag.AttachedTiles, diag.ReadyTiles, diag.ActiveBitmapDecodes
        };
    }

    internal object Events() =>
        _events.Invoke(_viewer, null) ?? throw new InvalidOperationException("Missing diagnostic events.");
}
