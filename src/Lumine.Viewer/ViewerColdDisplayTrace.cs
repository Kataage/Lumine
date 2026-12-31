using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Lumine.Viewer;

// Only used in isolated Windows evidence jobs. This witness retains no
// source files, native references, cache entries or lease ownership.
internal readonly record struct ViewerColdDisplayRect(double X, double Y, double Width, double Height)
{
    internal static ViewerColdDisplayRect From(Rect rect) =>
        new(rect.X, rect.Y, rect.Width, rect.Height);
}

internal readonly record struct ViewerColdDisplayGeometry(
    long Ticks, long Index, long? AssetId, long? SourceRevision, long Attempt, long AssignedAttempt,
    bool Attached, bool Ready, bool HasSource, bool Arranged, bool Visible, bool Wrapped,
    ViewerColdDisplayRect? ImageBounds);

internal readonly record struct ViewerColdDisplayEvent(
    long Ticks, long Index, long Attempt, string Kind, long AssetId, long SourceRevision,
    int A, int B, int C, ViewerColdDisplayRect? SourceRect, ViewerColdDisplayRect? DestinationRect);

internal sealed class ViewerColdDisplayTrace(bool observeDraw)
{
    private const int Capacity = 32768;
    private readonly ViewerColdDisplayEvent[] _events = new ViewerColdDisplayEvent[Capacity];
    private readonly int[] _published = new int[Capacity];
    private long _claimed;
    private long _attempt;

    internal bool ObserveDraw { get; } = observeDraw;
    internal static bool IsTarget(long index) => index is >= 24 and <= 35;

    internal long Begin(long index, string kind)
    {
        if (!IsTarget(index)) return 0;
        var attempt = Interlocked.Increment(ref _attempt);
        Record(index, attempt, kind);
        return attempt;
    }

    internal void Record(long index, long attempt, string kind, long assetId = 0, long revision = 0)
    {
        if (attempt == 0) return;
        Publish(new ViewerColdDisplayEvent(Stopwatch.GetTimestamp(), index, attempt, kind, assetId,
            revision, 0, 0, 0, null, null));
    }

    internal void RecordPlan(long index, string kind, int attached, int ready, int decodes)
    {
        if (!IsTarget(index)) return;
        Publish(new ViewerColdDisplayEvent(Stopwatch.GetTimestamp(), index, 0, kind, 0, 0,
            attached, ready, decodes, null, null));
    }

    internal void RecordDraw(long ticks, long index, long attempt, long assetId, long revision,
        bool sealedAtDraw, bool retiredAtDraw, Rect source, Rect destination)
    {
        Publish(new ViewerColdDisplayEvent(ticks, index, attempt, "Draw", assetId, revision,
            sealedAtDraw ? 1 : 0, retiredAtDraw ? 1 : 0, 0,
            ViewerColdDisplayRect.From(source), ViewerColdDisplayRect.From(destination)));
    }

    private void Publish(ViewerColdDisplayEvent value)
    {
        var slot = Interlocked.Increment(ref _claimed) - 1;
        if ((ulong)slot >= Capacity) return;
        _events[slot] = value;
        Volatile.Write(ref _published[slot], 1);
    }

    internal object Snapshot()
    {
        var claimed = Volatile.Read(ref _claimed);
        var count = (int)Math.Min(claimed, Capacity);
        var result = new List<ViewerColdDisplayEvent>(count);
        for (var i = 0; i < count; i++)
            if (Volatile.Read(ref _published[i]) != 0)
                result.Add(_events[i]);
        return new
        {
            Revision = "aa494a2e4fff3aec4176e8e75612dd4ddc1c1c98",
            Frequency = Stopwatch.Frequency,
            ObserveDraw,
            Events = result.ToArray(),
            Dropped = Math.Max(0, claimed - Capacity),
            Pending = count - result.Count
        };
    }
}

// Same underlying Bitmap, same IImage.Size and Draw arguments. This
// wrapper does not own a lease, dispose anything, alter priority, or
// establish raster inclusion/present. Draw is a CPU callback witness.
internal sealed class ViewerColdDisplayDrawImage(Bitmap bitmap, ViewerColdDisplayTrace trace,
    long index, long attempt, long assetId, long revision) : IImage
{
    private int _sealed;
    private int _retired;
    public Size Size => bitmap.Size;
    internal void Seal() => Volatile.Write(ref _sealed, 1);
    internal void Retire() => Volatile.Write(ref _retired, 1);

    public void Draw(DrawingContext context, Rect sourceRect, Rect destRect)
    {
        var ticks = Stopwatch.GetTimestamp();
        var sealedAtDraw = Volatile.Read(ref _sealed) != 0;
        var retiredAtDraw = Volatile.Read(ref _retired) != 0;
        ((IImage)bitmap).Draw(context, sourceRect, destRect);
        trace.RecordDraw(ticks, index, attempt, assetId, revision, sealedAtDraw,
            retiredAtDraw, sourceRect, destRect);
    }
}
