using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Pointer = Avalonia.Input.Pointer;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

// Opt-in, mounted correctness control. It measures decoded residency/reuse
// for identity-distinct memory keys, not source throughput or pixel/frame
// timing. Normal Viewer.Smoke and all acceptance gates remain untouched.
internal static class MountedBoundaryGuardProbe
{
    private const int Count = 96;
    private const int ExpectedColumns = 6;
    private const int WheelPixels = 50;
    private const int DrainMs = 10000;
    private const string Frozen = "7963eda2e737f8aa1ff6f8ac7757d48c9f342cbc";

    internal static async Task RunAsync(string thumbnailPath, string mode)
    {
        Require(mode is "reference" or "candidate", "Set LUMINE_MOUNTED_BOUNDARY_GUARD=reference|candidate.");
        var png = await File.ReadAllBytesAsync(thumbnailPath);
        Require(png.Length > 0, "Missing control image.");
        var inputDigest = SHA256.HashData(png);
        await using var headless = HeadlessUnitTestSession.StartNew(typeof(TestApplication));
        await headless.Dispatch(async () =>
        {
            await VerifyBoundaryAsync(thumbnailPath, png, mode, bottom: false);
            await VerifyBoundaryAsync(thumbnailPath, png, mode, bottom: true);
            return 0;
        }, CancellationToken.None);
        Require(inputDigest.AsSpan().SequenceEqual(SHA256.HashData(png)),
            "Immutable synthetic encoded image bytes changed.");
    }

    private static async Task VerifyBoundaryAsync(
        string path, byte[] png, string mode, bool bottom)
    {
        // Same fixed mounted geometry for reference and candidate. The small
        // provider gate is fixture setup only: without it a previous inward
        // lookahead could prewarm a target and invalidate the negative.
        var provider = new ExactMemoryGateProvider(path, png);
        var options = new ViewerOptions
        {
            TileWidth = 180, TileHeight = 180, TileSpacing = 8,
            PrefetchRows = 2, PrefetchDelay = TimeSpan.FromMilliseconds(8),
            DecodedBitmapEntryLimit = 512,
            DecodedBitmapByteLimit = 512L * 1024 * 1024
        };
        await using var session = new ViewerSession(new DirectFixtureAssetProvider(Count), provider, options);
        var viewer = new ThumbnailViewerControl(session, ViewerLayoutMode.Grid, 1);
        // Subscribe BEFORE assigning the content to a Window or mounting it.
        // Provider admissions alone cannot detect a coalesced FG tile waiter.
        using var history = new ContainerHistory(viewer);
        var window = new Window { Width = 1200, Height = 850, Content = viewer };
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var end = bottom ? "bottom" : "top";
        try
        {
            window.Show();
            var geometry = await WaitForBoundaryGeometryAsync(window, viewer, bottom: false);
            if (bottom)
            {
                // Geometry positioning, not a thumbnail-ready or residency wait.
                // Held FG/Interactive ensures a prior top predecode cannot qualify
                // the bottom target; that target is checked independently below.
                viewer.ScrollToAsset(Count - 1);
                // ScrollIntoView guarantees visibility, not the exact scroll
                // boundary: the bottom list padding can remain below the clip.
                // Establish the last row, then clamp only that residual inset.
                var finalRow = await WaitForBoundaryGeometryAsync(window, viewer,
                    bottom: true, requireClamped: false);
                var finalScroller = finalRow.Scroller;
                var bottomOffset = Math.Max(0, finalScroller.Extent.Height - finalScroller.Viewport.Height);
                var residual = bottomOffset - finalScroller.Offset.Y;
                Require(residual >= 0 && residual <= ((ListBox)viewer.Content!).Padding.Bottom + 1,
                    "Final-row positioning left more than the bottom inset.");
                finalScroller.Offset = new Vector(finalScroller.Offset.X, bottomOffset);
                geometry = await WaitForBoundaryGeometryAsync(window, viewer, bottom: true);
            }

            var columns = geometry.Columns;
            var totalRows = (Count + columns - 1) / columns;
            var heading = bottom ? -1 : 1; // movement into the library
            var outward = -heading;       // actual user's clamped wheel intent
            var nearest = bottom ? geometry.FirstVisibleRow - 1 : geometry.LastVisibleRow + 1;
            var next = nearest + heading; // first ordinal changed by the guard
            Require(nearest >= 0 && nearest < totalRows && next >= 0 && next < totalRows,
                "Boundary control does not have two valid offscreen rows.");
            Require(bottom ? geometry.LastVisibleRow == totalRows - 1 : geometry.FirstVisibleRow == 0,
                "Actual planner edge is not a library boundary.");
            var nearestIds = RowIds(nearest, columns);
            var targetIds = RowIds(next, columns);
            var nearestBounds = geometry.BoundsFor(nearest);
            var nextBounds = geometry.BoundsFor(next);
            Require(!Intersects(nearestBounds, geometry.Viewport) &&
                    !Intersects(nextBounds, geometry.Viewport)
                    && !geometry.Rows.Any(r => r.Index == next),
                "Target row must be truly offscreen and unrealized; do not count overscan/previous mounts.");
            // Bottom positioning may have left a far-seek admission still
            // running. Either original plan must allow this genuine ordinal1.
            var visibleRows = geometry.LastVisibleRow - geometry.FirstVisibleRow + 1;
            foreach (bool far in new[] { false, true })
            {
                var plan = ThumbnailViewerControl.ResolveDirectionalLookaheadForSmoke(
                    isList: false, options.PrefetchRows, visibleRows, columns,
                    session.Diagnostics.AttachedTiles, options, isFarSeek: far);
                Require(plan.PreferredBitmapRows >= 2,
                    "Original bounded plan cannot test a second offscreen row.");
            }
            Require(viewer.ViewportReadiness.UnreadyTiles > 2 && provider.Active > 0,
                "Controlled foreground gate not actually held.");

            // Each asset uses a distinct memory cache identity even though the
            // tiny synthetic PNG bytes are shared; file-backed path identity
            // would otherwise alias the bitmaps and invalidate the witness.
            var resident = new ExactResidency(viewer, session);
            var before = resident.Read(targetIds);
            Require(before.All(x => !x.Descriptor && !x.Bitmap) &&
                    targetIds.All(id => !provider.Demanded(id)),
                "Target already demanded or resident before outward input.");
            var beforeOutwardHistory = history.AssertNeverPrepared(targetIds);
            var beforeOutwardLookahead = viewer.LookaheadDiagnostics;
            var idleProgressiveBefore = viewer.IdleProgressiveRowsPreparedForSmoke;
            // At a clamped edge the source policy admits only the
            // opposite source range (two rows in this exact Grid case).
            // Do not add extra background requests outside that envelope.
            var allowedRows = Enumerable.Range(geometry.FirstVisibleRow,
                    geometry.LastVisibleRow - geometry.FirstVisibleRow + 1)
                .Append(nearest).Append(next).ToHashSet();
            var outsideIds = Enumerable.Range(1, Count).Select(id => (long)id)
                .Where(id => !allowedRows.Contains((int)((id - 1) / columns))).ToArray();
            var outsideRequestsBefore = outsideIds.Select(provider.Requests).ToArray();

            var scroller = geometry.Scroller;
            double anchorOffset = scroller.Offset.Y;
            long outwardTick = Stopwatch.GetTimestamp();
            RouteWheel(window, viewer, scroller, pointer, outward);
            Dispatcher.UIThread.RunJobs();
            var clamped = ReadGeometry(viewer);
            Require(clamped is not null && clamped.AtBoundary(bottom) &&
                    Math.Abs(scroller.Offset.Y - anchorOffset) < 1 &&
                    viewer.CurrentScrollIntentDirection == outward &&
                    viewer.LookaheadDiagnostics.LastScheduledDirection == outward &&
                    clamped.FirstVisibleRow == geometry.FirstVisibleRow &&
                    clamped.LastVisibleRow == geometry.LastVisibleRow,
                "Outward input did not establish exact clamped boundary intent.");
            Require(resident.Read(targetIds).All(x => !x.Descriptor && !x.Bitmap)
                    && targetIds.All(id => !provider.Demanded(id)),
                "Outward setup was contaminated by previous thumbnail readiness.");
            _ = history.AssertNeverPrepared(targetIds);

            // Fixed 10s idle sample using original lookahead lifetime, not a
            // wait-until-target-ready retry. No production timer alteration.
            provider.ReleaseForeground();
            await WaitFromAsync(outwardTick, DrainMs);
            Dispatcher.UIThread.RunJobs();
            var boundarySampleMs = Stopwatch.GetElapsedTime(outwardTick).TotalMilliseconds;
            Require(boundarySampleMs >= DrainMs, "Fixed boundary idle sample was early.");
            AssertDrained(viewer, provider, options);
            var settled = ReadGeometry(viewer);
            Require(settled is not null && settled.AtBoundary(bottom)
                    && settled.FirstVisibleRow == geometry.FirstVisibleRow
                    && settled.LastVisibleRow == geometry.LastVisibleRow
                    && !settled.Rows.Any(r => r.Index == next)
                    && Math.Abs(settled.Pitch - geometry.Pitch) < 1
                    && Math.Abs(settled.Offset - geometry.Offset) < 1
                    && Math.Abs(settled.Viewport.Height - geometry.Viewport.Height) < 1
                    && Math.Abs(settled.Viewport.Width - geometry.Viewport.Width) < 1
                    && Math.Abs(settled.Viewport.X - geometry.Viewport.X) < 1
                    && Math.Abs(settled.Viewport.Y - geometry.Viewport.Y) < 1
                    && Math.Abs(settled.BoundsFor(next).Y - nextBounds.Y) < 1
                    && !Intersects(settled.BoundsFor(next), settled.Viewport)
                    && viewer.CurrentScrollIntentDirection == outward,
                "Boundary moved or target/geometry changed during fixed idle control.");
            var priorHistory = history.AssertNeverPrepared(targetIds);
            var lookahead = viewer.LookaheadDiagnostics;
            Require(lookahead.EligibleForPredecode > beforeOutwardLookahead.EligibleForPredecode
                    && lookahead.LastPredecodeStartIndex == (long)nearest * columns
                    && lookahead.BitmapsPredecoded > beforeOutwardLookahead.BitmapsPredecoded
                    && lookahead.LastScheduledDirection == outward,
                "No new real fallback predecode at the exact nearest row with outward schedule.");
            var idleProgressiveAfter = viewer.IdleProgressiveRowsPreparedForSmoke;
            var outsideRequestsAfter = outsideIds.Select(provider.Requests).ToArray();
            var boundaryReadBeginMs = Stopwatch.GetElapsedTime(outwardTick).TotalMilliseconds;
            var nearestReady = resident.Read(nearestIds);
            var nextReady = resident.Read(targetIds);
            var boundaryReadEndMs = Stopwatch.GetElapsedTime(outwardTick).TotalMilliseconds;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "boundary_after_fixed_idle", diagnostic_only = true, baseline = Frozen,
                mode, boundary = end, columns, first = geometry.FirstVisibleRow,
                last = geometry.LastVisibleRow, anchorOffset, outward, heading,
                nearest, next, nearestIds, targetIds, before, nearestReady, nextReady,
                targetRequests = targetIds.Select(provider.Requests).ToArray(),
                scheduledIdleMs = DrainMs, actualIdleMs = boundarySampleMs,
                boundaryReadBeginMs, boundaryReadEndMs,
                beforeOutwardHistory, priorHistory,
                beforeOutwardLookahead, afterOutwardLookahead = lookahead,
                idleProgressiveBefore, idleProgressiveAfter,
                outsideRequestsBefore, outsideRequestsAfter,
                lookahead.LastPredecodeStartIndex, lookahead.EligibleForPredecode,
                lookahead.BitmapsPredecoded
            }));
            Require(idleProgressiveAfter == idleProgressiveBefore,
                "Clamped outward intent initiated progressive idle preparation.");
            Require(outsideRequestsBefore.Zip(outsideRequestsAfter)
                    .All(pair => pair.First.Id == pair.Second.Id &&
                                 pair.First.Background == pair.Second.Background),
                "Clamped outward intent admitted background outside the bounded neighbour range.");
            Require(nearestReady.All(x => x.Descriptor && x.Bitmap),
                "Even the original nearest valid row failed to prepare.");
            Require(targetIds.All(id => !provider.Demanded(id) && provider.CompletedBackground(id) > 0),
                "Target must have completed source-only work without foreground/interactive demand.");
            if (mode == "reference")
                Require(nextReady.All(x => !x.Descriptor && !x.Bitmap),
                    "Reference negative missing: second offscreen row not cold at boundary.");
            else
                Require(nextReady.All(x => x.Descriptor && x.Bitmap),
                    "Candidate failed exact second offscreen row bitmap preparation.");

            // Predeclare inward route solely from stable geometry. Move just
            // enough 50px routed notches to expose the entire target row; no
            // per-notch readiness wait or favorable capture repetition.
            var requestedDistance = bottom
                ? geometry.Viewport.Y + 1 - nextBounds.Y
                : nextBounds.Bottom - geometry.Viewport.Bottom + 1;
            int notches = checked((int)Math.Ceiling(Math.Max(1, requestedDistance) / WheelPixels));
            var projected = nextBounds.Translate(new Vector(0, -heading * WheelPixels * notches));
            Require(notches > 0 && notches * WheelPixels <= geometry.Viewport.Height &&
                    projected.Y >= geometry.Viewport.Y - 1
                    && projected.Bottom <= geometry.Viewport.Bottom + 1,
                "Fixed inward route cannot fully expose selected row within one viewport.");
            var demandBefore = targetIds.Select(provider.Requests).ToArray();
            long lastInputTick = 0;
            for (int i = 0; i < notches; ++i)
            {
                var old = scroller.Offset.Y;
                lastInputTick = Stopwatch.GetTimestamp();
                RouteWheel(window, viewer, scroller, pointer, heading);
                Require(Math.Abs(scroller.Offset.Y - old - heading * WheelPixels) < 1 &&
                        viewer.CurrentScrollIntentDirection == heading,
                    "Inward route changed from fixed ordinary wheel notches.");
            }

            // Exactly one ordinary dispatcher/layout observation, not a
            // readiness spin. This is mounted reuse, not a first-frame timer.
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var revealed = ReadGeometry(viewer)
                ?? throw new InvalidOperationException("Missing inward viewport geometry.");
            Require(revealed.Rows.Any(r => r.Index == next && Intersects(r.Bounds, revealed.Viewport))
                    && revealed.FirstVisibleRow <= next && revealed.LastVisibleRow >= next,
                "Inward route did not mount and expose exact target row.");
            var targetBodies = ReadFullyExposedTileBodies(viewer, revealed, next, targetIds);
            var warm = targetIds.Select(id =>
                viewer.GetReadyTileTiming(id - 1) is { WarmBitmap: true } timing
                && timing.Index == id - 1).ToArray();
            var demandAfter = targetIds.Select(provider.Requests).ToArray();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "first_inward_layout", diagnostic_only = true, baseline = Frozen, mode, boundary = end,
                columns, first = geometry.FirstVisibleRow, last = geometry.LastVisibleRow,
                anchorOffset, outward, heading, nearest, next, nearestIds, targetIds,
                outwardEvents = 1, inwardEvents = notches,
                before, nearestReady, nextReady, warm, demandBefore, demandAfter,
                targetBodies,
                extraBackgroundCalls = demandAfter.Sum(x => x.Background) - demandBefore.Sum(x => x.Background),
                lookahead.LastPredecodeStartIndex, lookahead.EligibleForPredecode,
                lookahead.BitmapsPredecoded
            }));
            if (mode == "candidate")
            {
                Require(warm.All(x => x) && targetIds.All(id => !provider.Demanded(id)),
                    "Candidate did not synchronously reuse all exact previously resident bitmaps.");
                Require(demandBefore.SequenceEqual(demandAfter),
                    "Warm reuse confirmed, but additional target speculation/request before first inward layout observation.");
            }

            await WaitFromAsync(lastInputTick, DrainMs);
            Dispatcher.UIThread.RunJobs();
            var inwardDrainMs = Stopwatch.GetElapsedTime(lastInputTick).TotalMilliseconds;
            Require(inwardDrainMs >= DrainMs, "Fixed inward drain sample was early.");
            AssertDrained(viewer, provider, options);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                phase = "inward_drain", mode, boundary = end,
                scheduledIdleMs = DrainMs, actualIdleMs = inwardDrainMs, drained = true
            }));
        }
        finally
        {
            // The gate is only fixture control; don't strand the ordinary
            // disposal on a failed test precondition.
            provider.ReleaseForeground();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await viewer.DrainBitmapReleasesAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task WaitFromAsync(long origin, int ms)
    {
        // Wait only until the fixed monotonic sample time, never on
        // thumbnail target state. Avoid rounding a short delay below 10s.
        while (true)
        {
            var remaining = TimeSpan.FromMilliseconds(ms) - Stopwatch.GetElapsedTime(origin);
            if (remaining <= TimeSpan.Zero)
                return;
            await Task.Delay(remaining < TimeSpan.FromMilliseconds(1)
                ? TimeSpan.FromMilliseconds(1) : remaining);
        }
    }

    private static async Task<Geometry> WaitForBoundaryGeometryAsync(
        Window window, ThumbnailViewerControl viewer, bool bottom, bool requireClamped = true)
    {
        Require(requireClamped || bottom, "Only bottom setup may observe final-row visibility before clamping.");
        var start = Stopwatch.GetTimestamp();
        Geometry? prior = null;
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(2))
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var current = ReadGeometry(viewer);
            if (current is not null && (!requireClamped || current.AtBoundary(bottom))
                && (bottom ? current.LastVisibleRow == (Count - 1) / current.Columns
                           : current.FirstVisibleRow == 0))
            {
                if (prior is not null && current.StableWith(prior))
                    return current;
                prior = current;
            }
            else
            {
                prior = null;
            }
            // Geometry-only fixture setup; foreground stays held.
            await Task.Delay(1);
        }
        throw new InvalidOperationException("Could not establish fixed stable boundary geometry.");
    }

    private static Geometry? ReadGeometry(ThumbnailViewerControl viewer)
    {
        Dispatcher.UIThread.VerifyAccess();
        var list = viewer.GetVisualDescendants().OfType<ListBox>().SingleOrDefault();
        var scroller = list?.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (list is null || scroller is null || viewer.Columns != ExpectedColumns ||
            !scroller.IsArrangeValid || scroller.Viewport.Width <= 0 || scroller.Viewport.Height <= 0
            || !double.IsFinite(scroller.Viewport.Width) || !double.IsFinite(scroller.Viewport.Height)
            || !double.IsFinite(scroller.Offset.Y)
            || !double.IsFinite(scroller.Extent.Height)
            || viewer.FirstVisibleAssetIndex is not { } first
            || viewer.LastVisibleAssetIndex is not { } last || first < 0 || last < first)
            return null;
        var presenter = scroller.GetVisualDescendants()
            .OfType<ScrollContentPresenter>().SingleOrDefault();
        if (presenter is null || !presenter.ClipToBounds || !presenter.IsArrangeValid
            || presenter.TranslatePoint(default, scroller) is not { } clipOrigin
            || !double.IsFinite(clipOrigin.X) || !double.IsFinite(clipOrigin.Y)
            || Math.Abs(presenter.Bounds.Width - scroller.Viewport.Width) > 1
            || Math.Abs(presenter.Bounds.Height - scroller.Viewport.Height) > 1
            || presenter.Bounds.Width <= 0 || presenter.Bounds.Height <= 0)
            return null;
        var viewport = new Rect(clipOrigin, presenter.Bounds.Size);
        var rows = new List<RowGeometry>();
        foreach (var container in list.GetRealizedContainers())
        {
            var index = list.IndexFromContainer(container);
            if (index < 0 || !container.IsArrangeValid ||
                container.TranslatePoint(default, scroller) is not { } p ||
                !double.IsFinite(p.X) || !double.IsFinite(p.Y) ||
                !double.IsFinite(container.Bounds.Width) || !double.IsFinite(container.Bounds.Height) ||
                container.Bounds.Width <= 0 || container.Bounds.Height <= 0)
                return null;
            rows.Add(new(index, new Rect(p, container.Bounds.Size)));
        }
        rows.Sort((a, b) => a.Index.CompareTo(b.Index));
        if (rows.Count < 2 || rows.Select(r => r.Index).Distinct().Count() != rows.Count)
            return null;
        var pitch = (rows[1].Bounds.Y - rows[0].Bounds.Y) / (rows[1].Index - rows[0].Index);
        if (!double.IsFinite(pitch) || pitch <= 0 ||
            rows.Any(r => Math.Abs(r.Bounds.Y - rows[0].Bounds.Y -
                (r.Index - rows[0].Index) * pitch) > 1
                || Math.Abs(r.Bounds.Height - rows[0].Bounds.Height) > 1))
            return null;
        return new(scroller, viewer.Columns, checked((int)(first / viewer.Columns)),
            checked((int)(last / viewer.Columns)),
            viewport, rows.ToArray(), pitch, scroller.Offset.Y);
    }

    // Pinned private tile type/property used only as an exact read-only
    // witness. No callbacks into product load/arrange/lease code.
    private static readonly Type TileType = typeof(ThumbnailViewerControl)
        .GetNestedType("ViewerTileControl", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Frozen tile type changed.");
    private static readonly PropertyInfo TileIndex = TileType.GetProperty("Index")
        ?? throw new InvalidOperationException("Frozen tile Index property changed.");

    private static IEnumerable<Control> ExactTiles(Control container) =>
        container.GetVisualDescendants().OfType<Control>().Where(c => c.GetType() == TileType);

    private static long AssetId(Control tile) => TileIndex.GetValue(tile) is long index
        ? checked(index + 1) : throw new InvalidOperationException("Exact tile identity unavailable.");

    private static TileBody[] ReadFullyExposedTileBodies(ThumbnailViewerControl viewer,
        Geometry geometry, int row, long[] ids)
    {
        var list = viewer.Content as ListBox
            ?? throw new InvalidOperationException("Gallery ListBox changed.");
        var container = list.GetRealizedContainers().Single(c => list.IndexFromContainer(c) == row);
        var result = new List<TileBody>(ids.Length);
        foreach (var tile in ExactTiles(container))
        {
            var id = AssetId(tile);
            Require(tile.IsArrangeValid && tile.IsEffectivelyVisible &&
                    tile.Bounds.Width > 0 && tile.Bounds.Height > 0 &&
                    double.IsFinite(tile.Bounds.Width) && double.IsFinite(tile.Bounds.Height),
                "Target tile has invalid arranged body.");
            var origin = tile.TranslatePoint(default, geometry.Scroller)
                ?? throw new InvalidOperationException("Target tile has no mounted coordinate.");
            var bounds = new Rect(origin, tile.Bounds.Size);
            var clip = geometry.Viewport;
            Require(double.IsFinite(origin.X) && double.IsFinite(origin.Y)
                    && bounds.X >= clip.X - .5 && bounds.Y >= clip.Y - .5
                    && bounds.Right <= clip.Right + .5 && bounds.Bottom <= clip.Bottom + .5,
                "Exact target tile body is not fully within actual viewport clip.");
            result.Add(new(id, bounds.X, bounds.Y, bounds.Width, bounds.Height));
        }
        var ordered = result.OrderBy(x => x.Id).ToArray();
        Require(ordered.Select(x => x.Id).SequenceEqual(ids),
            "Mounted target row does not contain every exact expected asset index.");
        return ordered;
    }

    private sealed record TileBody(long Id, double X, double Y, double Width, double Height);

    private static void RouteWheel(Window window, ThumbnailViewerControl viewer,
        ScrollViewer scroller, Pointer pointer, int direction)
    {
        var point = scroller.TranslatePoint(new Point(scroller.Bounds.Width / 2,
            scroller.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("Missing gallery wheel point.");
        var target = window.InputHitTest(point) as InputElement
            ?? throw new InvalidOperationException("Missing hit-tested gallery input element.");
        var before = viewer.RoutedWheelEventCount;
        target.RaiseEvent(new PointerWheelEventArgs(target, pointer, window, point, 0,
            new PointerPointProperties(), KeyModifiers.None, new Vector(0, -direction)));
        Require(viewer.RoutedWheelEventCount == before + 1,
            "Routed wheel did not reach mounted gallery exactly once.");
    }

    private static void AssertDrained(ThumbnailViewerControl viewer,
        ExactMemoryGateProvider provider, ViewerOptions options)
    {
        var d = viewer.Diagnostics;
        Require(d.InFlightThumbnailRequests == 0 && d.ActiveBitmapDecodes == 0 &&
                provider.Active == 0 && d.ThumbnailRequestsFailed == 0 && d.TileLoadFailures == 0 &&
                d.DecodedBitmapEntries <= options.DecodedBitmapEntryLimit &&
                d.DecodedBitmapBytes <= options.DecodedBitmapByteLimit && d.PeakConcurrentBitmapDecodes <= 2,
            "Existing 10-second drain/resource oracle failed.");
    }

    private static long[] RowIds(int row, int columns) =>
        Enumerable.Range(row * columns + 1, Math.Min(columns, Count - row * columns))
            .Select(i => (long)i).ToArray();

    private static bool Intersects(Rect a, Rect b)
    {
        var clip = a.Intersect(b);
        return clip.Width > 0 && clip.Height > 0;
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }

    private sealed record RowGeometry(int Index, Rect Bounds);
    private sealed record Geometry(ScrollViewer Scroller, int Columns, int FirstVisibleRow,
        int LastVisibleRow, Rect Viewport, RowGeometry[] Rows, double Pitch, double Offset)
    {
        public bool AtBoundary(bool bottom) =>
            Math.Abs(Offset - (bottom ? Math.Max(0, Scroller.Extent.Height - Scroller.Viewport.Height) : 0)) < 1
            && Scroller.Extent.Height > Scroller.Viewport.Height;
        public Rect BoundsFor(int row) => Rows[0].Bounds.Translate(
            new Vector(0, (row - Rows[0].Index) * Pitch));
        public bool StableWith(Geometry other) => Columns == other.Columns &&
            FirstVisibleRow == other.FirstVisibleRow && LastVisibleRow == other.LastVisibleRow &&
            Math.Abs(Pitch - other.Pitch) < .01 && Math.Abs(Offset - other.Offset) < .01 &&
            Rows.SequenceEqual(other.Rows);
    }

    // Avalonia 12.1.3 VirtualizingStackPanel prepares every new/reused
    // container BEFORE AddInternalChild, then raises ContainerPrepared.
    // Track a conservative preparation history (stronger than just active
    // realization or provider admissions) from before Window attachment.
    private sealed class ContainerHistory : IDisposable
    {
        private const int EventCap = 4096;
        private readonly ThumbnailViewerControl _viewer;
        private readonly ListBox _list;
        private readonly Dictionary<Control, RowBinding> _preparing = new();
        private readonly Dictionary<Control, RowBinding> _prepared = new();
        private readonly HashSet<long> _possibleIds = [];
        private readonly List<ContainerEvent> _events = [];
        private bool _qualified = true;
        private int _lastColumns;
        private int _prepareCount, _preparedCount, _clearCount, _indexChangeCount;

        public ContainerHistory(ThumbnailViewerControl viewer)
        {
            _viewer = viewer;
            _list = viewer.Content as ListBox
                ?? throw new InvalidOperationException("Gallery ListBox changed.");
            Require(!_list.GetRealizedContainers().Any(),
                "Container history was initialized after realization.");
            _lastColumns = viewer.Columns;
            _list.PreparingContainer += OnPreparing;
            _list.ContainerPrepared += OnPrepared;
            _list.ContainerClearing += OnClearing;
            _list.ContainerIndexChanged += OnIndexChanged;
            _viewer.SizeChanged += OnSizeChanged;
        }

        private void OnSizeChanged(object? sender, SizeChangedEventArgs e) => ObserveColumns();
        private void ObserveColumns()
        {
            // The gallery initially measures/rebuilds its column count.
            // A still-active container's old index may map differently;
            // conservatively record both possibilities, not a false cold
            // result based only on final density or the final row number.
            var columns = _viewer.Columns;
            if (columns == _lastColumns)
                return;
            _lastColumns = columns;
            foreach (var pair in _prepared)
                Record("columns_changed", pair.Key, new(pair.Value.Index, columns), allowOutOfRange: true);
            foreach (var pair in _preparing)
                Record("columns_changed", pair.Key, new(pair.Value.Index, columns), allowOutOfRange: true);
        }

        private void OnPreparing(object? sender, ContainerPreparedEventArgs e)
        {
            ObserveColumns();
            ++_prepareCount;
            var binding = new RowBinding(e.Index, _viewer.Columns);
            if (_preparing.ContainsKey(e.Container))
                _qualified = false;
            _preparing[e.Container] = binding;
            Record("preparing", e.Container, binding);
        }

        private void OnPrepared(object? sender, ContainerPreparedEventArgs e)
        {
            ObserveColumns();
            ++_preparedCount;
            if (!_preparing.Remove(e.Container, out var pending) || pending.Index != e.Index)
                _qualified = false;
            var binding = new RowBinding(e.Index, _viewer.Columns);
            _prepared[e.Container] = binding;
            Record("prepared", e.Container, binding);
        }

        private void OnIndexChanged(object? sender, ContainerIndexChangedEventArgs e)
        {
            ObserveColumns();
            ++_indexChangeCount;
            if (!_prepared.TryGetValue(e.Container, out var prior) || prior.Index != e.OldIndex)
                _qualified = false;
            else
                Record("index_old", e.Container, prior);
            var binding = new RowBinding(e.NewIndex, _viewer.Columns);
            _prepared[e.Container] = binding;
            Record("index_new", e.Container, binding);
        }

        private void OnClearing(object? sender, ContainerClearingEventArgs e)
        {
            ObserveColumns();
            ++_clearCount;
            bool prepared = _prepared.Remove(e.Container, out var old);
            bool preparing = _preparing.Remove(e.Container, out var pending);
            if (prepared)
                Record("clearing", e.Container, old);
            if (preparing)
                Record("clearing_prepared_pending", e.Container, pending);
            if (!prepared && !preparing)
                _qualified = false;
        }

        private void Record(string kind, Control container, RowBinding binding,
            bool allowOutOfRange = false)
        {
            Dispatcher.UIThread.VerifyAccess();
            var columns = binding.Columns;
            var start = (long)binding.Index * columns;
            long[] inferred;
            if (binding.Index < 0 || columns <= 0 || start < 0 || start >= Count)
            {
                // A column transition may make an OLD container index
                // invalid at the NEW width. Its old mapping is retained.
                if (!allowOutOfRange)
                    _qualified = false;
                inferred = [];
            }
            else
            {
                inferred = Enumerable.Range(checked((int)start + 1),
                        (int)Math.Min(columns, Count - start))
                    .Select(i => (long)i).ToArray();
            }

            // Preparation may precede child template materialization.
            // Keep the conservative inferred range in all cases, and also
            // independently collect exact actual tile indices if present.
            var observed = ExactTiles(container).Select(AssetId).Distinct().Order().ToArray();
            if (observed.Any(id => id < 1 || id > Count))
                _qualified = false;
            if (kind == "prepared" && observed.Any(id => !inferred.Contains(id)))
                _qualified = false;
            foreach (var id in inferred.Concat(observed))
                _possibleIds.Add(id);
            if (_events.Count >= EventCap)
                _qualified = false;
            else
                _events.Add(new(Stopwatch.GetTimestamp(), kind, binding.Index,
                    columns, inferred, observed));
        }

        public AttachmentHistorySnapshot AssertNeverPrepared(long[] targetIds)
        {
            Dispatcher.UIThread.VerifyAccess();
            ObserveColumns();
            // Independent present-container audit: no unnoticed preparation
            // nor missing/index-mismatched event from the mounted virtualizer.
            foreach (var c in _list.GetRealizedContainers())
            {
                if (!_prepared.TryGetValue(c, out var binding)
                    || binding.Index != _list.IndexFromContainer(c))
                    _qualified = false;
            }
            var hits = targetIds.Where(id => _possibleIds.Contains(id)).ToArray();
            var snapshot = new AttachmentHistorySnapshot(
                _qualified && _preparing.Count == 0 && _prepareCount > 0 && _preparedCount > 0,
                _prepareCount, _preparedCount, _clearCount, _indexChangeCount,
                _possibleIds.Order().ToArray(), hits, _events.ToArray());
            if (!snapshot.Qualified || hits.Length != 0)
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    phase = "unqualified_attachment_history", targetIds, snapshot
                }));
            Require(snapshot.Qualified, "Passive container preparation/clear history incomplete; result inconclusive.");
            Require(hits.Length == 0,
                "Target identity was prepared/possibly attached before inward movement; result inconclusive.");
            return snapshot;
        }

        public void Dispose()
        {
            _list.PreparingContainer -= OnPreparing;
            _list.ContainerPrepared -= OnPrepared;
            _list.ContainerClearing -= OnClearing;
            _list.ContainerIndexChanged -= OnIndexChanged;
            _viewer.SizeChanged -= OnSizeChanged;
            _preparing.Clear();
            _prepared.Clear();
        }
        private readonly record struct RowBinding(int Index, int Columns);
    }

    private sealed record ContainerEvent(long Ticks, string Kind, int Row, int Columns,
        long[] PotentialIds, long[] ObservedTileIds);
    private sealed record AttachmentHistorySnapshot(bool Qualified, int Preparing, int Prepared,
        int Cleared, int IndexChanges, long[] EverPossibleIds, long[] TargetHits,
        ContainerEvent[] Events);

    private sealed class ExactMemoryGateProvider(string path, byte[] png) : IViewerThumbnailProvider
    {
        private readonly GatedPriorityThumbnailProvider _inner = new(path);
        private readonly ConcurrentDictionary<(long, ViewerThumbnailPriority), int> _requests = new();
        private readonly ConcurrentDictionary<long, int> _backgroundCompleted = new();
        private int _active;
        public int Active => Volatile.Read(ref _active);
        public void ReleaseForeground() => _inner.ReleaseForeground();
        private int Count(long id, ViewerThumbnailPriority priority) =>
            _requests.TryGetValue((id, priority), out int n) ? n : 0;
        public RequestCounts Requests(long id) => new(id,
            Count(id, ViewerThumbnailPriority.Foreground), Count(id, ViewerThumbnailPriority.Background),
            Count(id, ViewerThumbnailPriority.Interactive), CompletedBackground(id));
        public int CompletedBackground(long id) =>
            _backgroundCompleted.TryGetValue(id, out int n) ? n : 0;
        public bool Demanded(long id) => Count(id, ViewerThumbnailPriority.Foreground) > 0
            || Count(id, ViewerThumbnailPriority.Interactive) > 0;

        public async ValueTask<ViewerThumbnail> RequestAsync(ViewerAsset asset,
            ViewerThumbnailPriority priority, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _requests.AddOrUpdate((asset.Id, priority), 1, (_, n) => n + 1);
            Interlocked.Increment(ref _active);
            try
            {
                var thumbnail = await _inner.RequestAsync(asset, priority, cancellationToken);
                Require(thumbnail.CacheKey == $"prefetch-gate-{asset.Id}", "Unexpected fixture identity.");
                if (priority == ViewerThumbnailPriority.Background)
                    _backgroundCompleted.AddOrUpdate(asset.Id, 1, (_, n) => n + 1);
                // Distinct memory keys, never the shared fixture filename key.
                return thumbnail with { CachePath = string.Empty, EncodedBytes = png };
            }
            finally { Interlocked.Decrement(ref _active); }
        }
    }

    private sealed record RequestCounts(long Id, int Foreground, int Background,
        int Interactive, int CompletedBackground);

    // Read-only exact descriptor+cache map, same locking pattern as the
    // independent canonical FrozenBurstResidency. No lease or LRU touch.
    private sealed class ExactResidency
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly IDictionary _descriptors;
        private readonly IDictionary _entries;
        private readonly object _gate;
        private readonly PropertyInfo _asset;
        private readonly PropertyInfo _key;
        public ExactResidency(ThumbnailViewerControl viewer, ViewerSession session)
        {
            var field = typeof(ThumbnailViewerControl).GetField("_warmPresentations", Flags);
            var descriptorType = field?.FieldType.GenericTypeArguments.LastOrDefault();
            _asset = descriptorType?.GetProperty("Asset") ?? throw MissingLayout();
            _key = descriptorType?.GetProperty("CacheIdentity") ?? throw MissingLayout();
            _descriptors = field?.GetValue(viewer) as IDictionary ?? throw MissingLayout();
            _entries = typeof(DecodedBitmapCache).GetField("_entries", Flags)
                ?.GetValue(session.BitmapCache) as IDictionary ?? throw MissingLayout();
            _gate = typeof(DecodedBitmapCache).GetField("_gate", Flags)
                ?.GetValue(session.BitmapCache) ?? throw MissingLayout();
        }
        public Residency[] Read(long[] ids)
        {
            Dispatcher.UIThread.VerifyAccess();
            lock (_gate)
            {
                var result = new Residency[ids.Length];
                for (int i = 0; i < ids.Length; ++i)
                {
                    var id = ids[i];
                    var expectedKey = $"memory:prefetch-gate-{id}";
                    var descriptor = _descriptors[id - 1];
                    if (descriptor is not null)
                    {
                        var asset = _asset.GetValue(descriptor) as ViewerAsset;
                        Require(asset is not null && asset.Id == id && asset.SourceRevision == 1 &&
                            string.Equals(_key.GetValue(descriptor) as string, expectedKey, StringComparison.Ordinal),
                            "Descriptor does not identify exact synthetic asset/revision/memory key.");
                    }
                    // Bitmap presence is checked independently even without
                    // descriptor. This prevents aliasing/partial residency
                    // from falsely calibrating the cold reference.
                    result[i] = new(id, descriptor is not null, _entries.Contains(expectedKey));
                }
                return result;
            }
        }
        private static InvalidOperationException MissingLayout() => new InvalidOperationException(
            "Frozen exact descriptor/cache layout changed.");
    }

    private sealed record Residency(long Id, bool Descriptor, bool Bitmap);
}
