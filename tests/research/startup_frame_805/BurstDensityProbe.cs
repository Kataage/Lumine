using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.Core;

namespace Lumine.Viewer.Benchmarks;

// Opt-in headless diagnostic only. One public routed event per notch. No
// per-notch readiness/barrier or retry for a better looking raster.
internal static class BurstDensityProbe
{
    private const int Width = 1200;
    private const int Height = 850;
    private const int CadenceMs = 50;
    private const int LaterMs = 25;
    private const int DrainMs = 10000;
    private const int VisiblePx = 24;
    private const int ResidentDeadlineMs = 4000;
    private const int ResidentPollMs = 25;
    private static readonly string[] QueueKeys =
        ["InteractiveQueued", "ForegroundQueued", "BackgroundQueued", "ActiveWorkers"];
    private static readonly Color BlankColor = Color.Parse(LumineVisualPalette.SurfaceRaised);
    private static readonly int[] Route = [1, 1, 1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1, -1, -1,
        1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1];

    internal static async Task RunAsync(string root, string output, string? mode,
        string? start, bool trace, bool coldStage)
    {
        if (mode is not ("fixed" or "switch" or "dense"))
            throw new ArgumentException("Specify --burst-density-mode fixed, switch or dense.");
        if (start is not (null or "immediate" or "resident") || (start is not null && mode != "fixed"))
            throw new ArgumentException("--burst-density-start immediate|resident requires fixed Grid 1.");

        if (coldStage && (mode != "fixed" || start != "immediate" || trace))
            throw new ArgumentException("--burst-density-cold-stage requires fixed immediate route, without the older trace.");

        await using var heavy = await HeavyProvider.CreateAsync(root);
        await using var headless = HeadlessUnitTestSession.StartNew(typeof(BenchmarkApplication));
        var result = await headless.Dispatch(
            () => MeasureAsync(heavy, mode, start, trace, coldStage), CancellationToken.None);
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, result);
    }

    private static async Task<object> MeasureAsync(HeavyProvider heavy, string mode,
        string? start, bool trace, bool coldStage)
    {
        var options = ViewerOptions.FromResourcePolicy(CoreResourcePolicy.Default);
        await using var session = new ViewerSession(heavy, heavy, options);
        var viewer = new ThumbnailViewerControl(session, ViewerLayoutMode.Grid, mode is "switch" or "dense" ? 0 : 1);
        var exact = start is null ? null : new FrozenBurstResidency(viewer, session);
        var tileTrace = trace ? new OptionalBurstTileTrace(viewer) : null;
        var cold = coldStage ? new ColdTileStageProbe(viewer) : null;
        var marker = new Border
        {
            Width = 12, Height = 12, Background = new SolidColorBrush(Token(0)), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
        };
        var overlay = new Grid();
        overlay.Children.Add(viewer);
        overlay.Children.Add(marker);
        var window = new Window { Width = Width, Height = Height, Content = overlay };
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        long origin = Stopwatch.GetTimestamp();
        double Now() => Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
        async Task WaitUntil(double deadline)
        {
            while (Now() < deadline)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, deadline - Now())));
        }
        var palette = Enumerable.Range(1, checked((int)heavy.Count))
            .Select(id => ToColor(HeavyProvider.ExpectedRgb(id))).ToArray();
        var steps = new List<Step>(Route.Length);

        try
        {
            window.Show();
            // Only the STARTING state is ready-gated, identically across arms,
            // before Grid 0->1 and before the fixed-cadence clock begins.
            var setupLimit = Now() + 10000;
            while (viewer.ViewportReadiness is not { VisibleTiles: > 0, UnreadyTiles: 0 })
            {
                Require(Now() < setupLimit, "Initial ready viewport timed out.");
                await Task.Delay(3);
            }
            var initialColumns = viewer.Columns;
            Require(initialColumns == (mode is "switch" or "dense" ? 9 : 6), "Unexpected initial density.");
            // Two explicit marker reads verify that a fictitious generation
            // is not accidentally accepted and that the marker can be read.
            Dispatcher.UIThread.RunJobs();
            var initialAxis = GridAxis.Read(window, viewer);
            var starting = initialAxis.Axis.Visible(initialAxis.Scroller.Offset.Y, palette.Length);
            var initial = Snapshot(0, starting);
            // Calibrate identity on the first two complete rows. A
            // partially shown bottom row can still be blank even when the
            // logical initial viewport is ready; retain that evidence.
            var calibration = initial.Cells?.Where(c => c.ExpectedId <= 2 * initialColumns).ToArray();
            // Separate observation only. Preserve the original first-read
            // result; later frames may characterize it but never turn it green.
            if (Environment.GetEnvironmentVariable("LUMINE_DIAGNOSTIC_INITIAL_ONLY") == "1")
            {
                var startupOriginalGate = calibration is not null && calibration.Length == 2 * initialColumns &&
                    calibration.All(c => c.State == "correct");
                var startupMarkerStarted = Now();
                int startupExpectedToken = 1;
                marker.Background = new SolidColorBrush(Token(startupExpectedToken));
                Dispatcher.UIThread.RunJobs();
                var startupSamples = new List<object>();
                var startupExpectedIds = starting.Select(c => c.Id).ToArray();
                var startupDue = Now();
                for (int i = 0; i < 13; i++)
                {
                    await WaitUntil(startupDue + i * 8);
                    var startupReadiness = ReadReadiness(startupExpectedIds);
                    var startupFrame = Snapshot(startupExpectedToken, starting);
                    var startupReady = viewer.ViewportReadiness;
                    startupSamples.Add(new { Sequence=i, LogicalReady=startupReady, Readiness=startupReadiness, Frame=startupFrame });
                    if (startupFrame.ObservedToken == startupExpectedToken)
                    {
                        startupExpectedToken++;
                        marker.Background = new SolidColorBrush(Token(startupExpectedToken));
                    }
                }
                var startupEnd = viewer.Diagnostics;
                var startupAfter = GridAxis.Read(window, viewer);
                return new
                {
                    mode, initial_columns=initialColumns,
                    original_gate=startupOriginalGate, original_initial=initial,
                    marker_started_ms=startupMarkerStarted, samples=startupSamples,
                    expected_ids=startupExpectedIds,
                    geometry_unchanged=startupAfter.Axis.Visible(startupAfter.Scroller.Offset.Y,palette.Length)
                        .Select(c=>c.Id).SequenceEqual(startupExpectedIds) && Math.Abs(startupAfter.Scroller.Offset.Y)<1,
                    provider=heavy.Diagnostics,
                    startupEnd.TileLoadFailures, startupEnd.ThumbnailRequestsFailed,
                    startupEnd.InFlightThumbnailRequests, startupEnd.ActiveBitmapDecodes
                };
            }
            Require(calibration is not null && calibration.Length == 2 * initialColumns &&
                calibration.All(c => c.State == "correct"),
                $"Initial marker or source-ID raster control did not calibrate: marker={initial.ObservedToken}; " +
                string.Join("; ", calibration?.Where(c => c.State != "correct") ?? []));

            var rebindStarted = Now();
            if (mode == "switch")
                viewer.SetLayout(ViewerLayoutMode.Grid, 1);
            marker.Background = new SolidColorBrush(Token(1));
            // A single setup/layout pass, not a rebind readiness wait.
            Dispatcher.UIThread.RunJobs();
            var (scroller, axis) = GridAxis.Read(window, viewer);
            Require(viewer.Columns == (mode == "dense" ? 9 : 6) && Math.Abs(scroller.Offset.Y) < 1,
                "Expected setup to keep the top anchor and selected density.");
            var previous = axis.Visible(scroller.Offset.Y, palette.Length);
            var topIds = previous.Select(cell => cell.Id).ToArray();
            var rebind = Snapshot(1, previous);
            var everVisible = starting.Select(c => c.Id).Concat(topIds).ToHashSet();
            var rebindEnded = Now();
            var armBounds = rebindEnded + (start == "resident" ? ResidentDeadlineMs : 0);
            var firstTargets = exact is null ? null : ObserveResidents(exact);
            var lastTargets = firstTargets;
            var lastWithinDeadline = firstTargets;
            var polls = firstTargets is null ? 0 : 1;
            long[]? anchorIntersections = null;
            if (exact is not null)
            {
                anchorIntersections = axis.Intersections(scroller.Offset.Y, FrozenBurstResidency.TargetIds);
                var priorIntersections = initialAxis.Axis.Intersections(initialAxis.Scroller.Offset.Y,
                    FrozenBurstResidency.TargetIds);
                Require(anchorIntersections.Length == 0 && priorIntersections.Length == 0,
                    "Exact target IDs intersected the viewport before the first gesture.");
                if (start == "resident")
                {
                    while (lastTargets is { AllResident: false } && Now() < armBounds)
                    {
                        await WaitUntil(Math.Min(armBounds, Now() + ResidentPollMs));
                        lastTargets = ObserveResidents(exact);
                        polls++;
                        if (lastTargets.AtMs <= armBounds)
                            lastWithinDeadline = lastTargets;
                    }
                }
            }
            ResidentSample? atFirstInput = null;
            var scheduledOrigin = Now(); // Apply the same absolute route after setup/conditional sample.

            for (int i = 0; i < Route.Length; i++)
            {
                var schedule = scheduledOrigin + i * CadenceMs;
                await WaitUntil(schedule);
                int direction = Route[i];
                var point = scroller.TranslatePoint(
                    new Point(scroller.Bounds.Width / 2, scroller.Bounds.Height / 2), window)
                    ?? throw new InvalidOperationException("Missing wheel point.");
                var target = window.InputHitTest(point) as InputElement
                    ?? throw new InvalidOperationException("Missing hit-tested wheel target.");
                var beforeOffset = scroller.Offset.Y;
                var beforeEvents = viewer.RoutedWheelEventCount;
                if (i == 0 && exact is not null)
                    atFirstInput = ObserveResidents(exact);
                var input = Now();
                long inputTicks = Stopwatch.GetTimestamp();
                target.RaiseEvent(new PointerWheelEventArgs(target, pointer, window, point, 0,
                    new PointerPointProperties(), KeyModifiers.None, new Vector(0, -direction)));
                var offset = scroller.Offset.Y;
                Require(viewer.RoutedWheelEventCount - beforeEvents == 1 &&
                    viewer.CurrentScrollIntentDirection == direction && Math.Abs(offset - beforeOffset - 50 * direction) < 1,
                    $"Wheel notch {i + 1} did not reach the gallery at expected offset/direction.");

                var expected = axis.Visible(offset, palette.Length);
                var expectedIds = expected.Select(cell => cell.Id).ToArray();
                var newlyVisible = expectedIds.Except(previous.Select(cell => cell.Id)).ToArray();
                var neverVisible = expectedIds.Where(everVisible.Add).ToArray();
                var token = 2 + 2 * i;
                marker.Background = new SolidColorBrush(Token(token));
                // Only the existing wave's selected exact asset range is
                // observed. No extra input, dispatch or render loop.
                var sampleCold = cold is not null && expected.Any(c => c.Id is >= 25 and <= 36);
                var raw = Snapshot(token, expected, sampleCold);
                // At most one dispatcher/render pair, even if its image is
                // stale. Record every notch and mark a missed later sample
                // instead of overrunning the input clock to obtain a pass.
                Dispatcher.UIThread.RunJobs();
                // Pair logical tile assignment before and after the raster
                // for exact first exposures. Sampling itself is timestamped.
                var targetSubset = exact is null ? [] :
                    newlyVisible.Intersect(FrozenBurstResidency.TargetIds).ToArray();
                var firstBefore = targetSubset.Length == 0 ? null : ReadReadiness(targetSubset);
                var first = Snapshot(token, expected, sampleCold);
                var firstDone = Now();
                var firstReady = ReadReadiness(newlyVisible);
                var laterDeadline = schedule + LaterMs;
                await WaitUntil(laterDeadline);
                Frame? later = null;
                Readiness? laterReady = null;
                Readiness? laterBefore = null;
                if (Now() < schedule + CadenceMs - 4)
                {
                    marker.Background = new SolidColorBrush(Token(token + 1));
                    Dispatcher.UIThread.RunJobs();
                    laterBefore = targetSubset.Length == 0 ? null : ReadReadiness(targetSubset);
                    later = Snapshot(token + 1, expected, sampleCold);
                    laterReady = ReadReadiness(newlyVisible);
                }
                steps.Add(new Step(i + 1, direction, schedule, input, inputTicks, input - schedule, offset,
                    firstDone, laterDeadline, expectedIds, newlyVisible, neverVisible,
                    firstBefore, firstReady, laterBefore, laterReady, raw, first, later));
                previous = expected;
            }

            Require(steps.Where(s => s.Direction == 1).SelectMany(s => s.NewIds).Distinct().Count() >= viewer.Columns &&
                steps.Where(s => s.Direction == -1).SelectMany(s => s.NewIds).Distinct().Count() >= viewer.Columns,
                "Burst did not expose meaningful new image IDs in both directions.");
            Require(Math.Abs(scroller.Offset.Y) < 1, "Burst did not return to its anchor.");
            var due = steps[^1].InputMs + DrainMs;
            await WaitUntil(due);
            Dispatcher.UIThread.RunJobs();
            var drainAt = Now();
            var end = viewer.Diagnostics;
            var provider = JsonSerializer.SerializeToElement(heavy.Diagnostics);
            var queue = provider.GetProperty("Queue");
            var drained = end.InFlightThumbnailRequests == 0 && end.ActiveBitmapDecodes == 0 &&
                QueueKeys.All(key => queue.GetProperty(key).GetInt32() == 0);
            marker.Background = new SolidColorBrush(Token(2 + 2 * Route.Length));
            Dispatcher.UIThread.RunJobs();
            var settled = Snapshot(2 + 2 * Route.Length, previous);
            var geometryVerified = GridAxis.Read(window, viewer).Axis.Visible(scroller.Offset.Y, palette.Length)
                .Select(c => c.Id).SequenceEqual(topIds);
            var preBurst = exact is null ? null : new
            {
                TargetIds = FrozenBurstResidency.TargetIds,
                AnchorIntersectingIds = anchorIntersections,
                WaitStartedMs = rebindEnded, WaitDeadlineMs = armBounds,
                WaitElapsedMs = scheduledOrigin - rebindEnded,
                PollCount = polls, First = firstTargets, Last = lastTargets,
                LastSampleWithinDeadline = lastWithinDeadline,
                BeforeFirstInput = atFirstInput,
                ResidentConditionMet = start == "resident"
                    ? lastWithinDeadline?.AllResident == true && atFirstInput?.AllResident == true
                    : (bool?)null
            };
            return new
            {
                version = 1, mode, start_condition = start, pre_burst = preBurst,
                exact_cold_attempts = cold?.Events(),
                OriginTicks = origin, TickFrequency = Stopwatch.Frequency, exact_tile_trace = tileTrace?.Snapshot(), cad_ms = CadenceMs, later_at_ms = LaterMs, min_visible_px = VisiblePx,
                width = Width, height = Height, initial_columns = initialColumns, columns = viewer.Columns,
                initial, rebind_ms = rebindEnded - rebindStarted, top_ids = topIds, rebind, steps,
                drain_ms = drainAt - steps[^1].InputMs,
                drained, geometry_verified = geometryVerified, settled, provider,
                ready = viewer.ViewportReadiness, lookahead = viewer.LookaheadDiagnostics,
                ready_cache = viewer.WarmPresentationDiagnostics, sources = session.SourceRequestsByPriority,
                cache = new
                {
                    end.DecodedBitmapBytes, end.DecodedBitmapEntries, end.PeakConcurrentBitmapDecodes,
                    options.DecodedBitmapEntryLimit, options.DecodedBitmapByteLimit
                },
                end.InFlightThumbnailRequests, end.ActiveBitmapDecodes, end.ThumbnailRequestsFailed,
                end.TileLoadFailures, end.ThumbnailRequestsCancelled
            };
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }

        ResidentSample ObserveResidents(FrozenBurstResidency probe)
        {
            var entries = probe.Snapshot();
            return new ResidentSample(Now(), Stopwatch.GetTimestamp(),
                entries.All(e => e.HasDescriptor && e.HasBitmap), entries);
        }

        Readiness ReadReadiness(long[] ids)
        {
            var at = Now();
            var timings = ids.Select(id => (id, timing: viewer.GetReadyTileTiming(id - 1))).ToArray();
            return new Readiness(at,
                timings.Where(pair => pair.timing is { WarmBitmap: true }).Select(pair => pair.id).ToArray(),
                timings.Where(pair => pair.timing is null).Select(pair => pair.id).ToArray());
        }

        Frame Snapshot(int expectedToken, Cell[] expected, bool sampleCold = false)
        {
            var beforeGeometry = sampleCold ? cold!.Sample(window) : null;
            var renderStart = Now();
            long renderStartTicks = Stopwatch.GetTimestamp();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var beforeRead = Now();
            long beforeReadTicks = Stopwatch.GetTimestamp();
            using var raster = window.GetLastRenderedFrame();
            if (raster is null)
            {
                var afterReadMs = Now();
                var afterReadTicks = Stopwatch.GetTimestamp();
                return new Frame(beforeRead, expectedToken, null, null, renderStart, beforeRead, afterReadMs,
                    renderStartTicks, beforeReadTicks, afterReadTicks,
                    beforeGeometry, sampleCold ? cold!.Sample(window) : null);
            }

            int? observedToken = null;
            CellResult[]? cells;
            using (var fb = raster.Lock())
            {
                Require(fb.Size.Width == Width && fb.Size.Height == Height &&
                    (fb.Format == PixelFormat.Rgba8888 || fb.Format == PixelFormat.Bgra8888), "Unexpected raster format.");
                var mark = Pixel(fb, Width - 6, 6);
                int candidate = (mark.R - 1) / 3;
                if (candidate >= 0 && candidate <= 2 + 2 * Route.Length && Token(candidate) == mark &&
                    mark == Pixel(fb, Width - 8, 8))
                    observedToken = candidate;
                // Do not inventory pixels in a frame with the wrong generation.
                // A correct marker proves compositor freshness only; exact
                // per-cell asset matches separately prove the gallery content.
                cells = observedToken == expectedToken ? Audit(fb, expected, palette) : null;
            }
            var endMs = Now();
            var endTicks = Stopwatch.GetTimestamp();
            return new Frame(beforeRead, expectedToken, observedToken, cells, renderStart, beforeRead, endMs,
                renderStartTicks, beforeReadTicks, endTicks, beforeGeometry,
                sampleCold ? cold!.Sample(window) : null);
        }
    }

    private static Color Token(int n) => Color.FromRgb((byte)(1 + 3 * n), (byte)(255 - 3 * n), 67);
    private static Color ToColor((byte R, byte G, byte B) rgb) => Color.FromRgb(rgb.R, rgb.G, rgb.B);
    private static Color Pixel(ILockedFramebuffer fb, int x, int y)
    {
        var index = y * fb.RowBytes + 4 * x;
        var rgba = fb.Format == PixelFormat.Rgba8888;
        return Color.FromRgb(Marshal.ReadByte(fb.Address, index + (rgba ? 0 : 2)),
            Marshal.ReadByte(fb.Address, index + 1), Marshal.ReadByte(fb.Address, index + (rgba ? 2 : 0)));
    }

    private static CellResult[] Audit(ILockedFramebuffer fb, Cell[] cells, Color[] palette)
    {
        var results = new CellResult[cells.Length];
        for (var i = 0; i < cells.Length; i++)
        {
            var cell = cells[i];
            var x = (int)cell.Box.Right - 26;
            var y = Math.Max((int)Math.Ceiling(cell.Box.Y) + 10, (int)Math.Ceiling(cell.Clip.Y) + 4);
            Require(cell.Clip.Contains(new Point(x, y)), "Sampling point is clipped.");
            var rgb = Pixel(fb, x, y);

            // Caption uses transparent black -> #46000000 -> #DC000000
            // in the bottom 74 px. Reverse wheel can expose only this part.
            // Sample on the right away from the filename and size glyphs.
            var t = Math.Clamp((y + 0.5 - (cell.Box.Bottom - 74)) / 74, 0, 1);
            var alpha = (t <= 0.35 ? 70 * t / 0.35 : 70 + 150 * (t - 0.35) / 0.65) / 255;
            var tolerance = Math.Max(3, 9 * (1 - alpha));
            bool Near(Color c) => Math.Abs(rgb.R - c.R * (1 - alpha)) <= tolerance &&
                Math.Abs(rgb.G - c.G * (1 - alpha)) <= tolerance &&
                Math.Abs(rgb.B - c.B * (1 - alpha)) <= tolerance;

            var matches = 0;
            int? observed = null;
            for (var index = 0; index < palette.Length; index++)
            {
                if (!Near(palette[index]))
                    continue;
                matches++;
                observed = index + 1;
            }
            if (matches != 1)
                observed = null;
            var state = observed == cell.Id ? "correct" : observed.HasValue ? "wrong" :
                matches == 0 && Near(BlankColor) ? "blank" : "unknown";
            results[i] = new CellResult(cell.Id, state, observed, x, y, rgb.R, rgb.G, rgb.B);
        }
        return results;
    }

    private sealed record GridAxis(Rect Viewport, Rect[] FirstRow, double Pitch, int Columns)
    {
        public static (ScrollViewer Scroller, GridAxis Axis) Read(Window window, ThumbnailViewerControl viewer)
        {
            var rows = viewer.GetVisualDescendants().OfType<ListBox>().Single();
            var scroller = rows.GetVisualDescendants().OfType<ScrollViewer>().First();
            var view = new Rect(scroller.TranslatePoint(default, window)!.Value, scroller.Viewport);
            Rect[] Row(int index)
            {
                var row = rows.GetRealizedContainers().Single(c => rows.IndexFromContainer(c) == index);
                return row.GetVisualDescendants().OfType<Avalonia.Controls.Image>()
                    .Select(image => image.FindAncestorOfType<Grid>()!)
                    .Select(grid => new Rect(grid.TranslatePoint(default, window)!.Value, grid.Bounds.Size)).ToArray();
            }
            var first = Row(0);
            var second = Row(1);
            Require(first.Length == viewer.Columns && second.Length == first.Length, "Wrong virtual row geometry.");
            var pitch = second[0].Y - first[0].Y;
            Require(pitch > first[0].Height, "Wrong virtual row pitch.");
            return (scroller, new GridAxis(view, first, pitch, viewer.Columns));
        }

        public long[] Intersections(double offset, IEnumerable<long> ids) =>
            ids.Where(id =>
            {
                var box = Bounds(offset, id - 1);
                var clipped = box.Intersect(Viewport);
                return clipped.Height > 0 && clipped.Width > 0;
            }).ToArray();

        private Rect Bounds(double offset, long index) =>
            FirstRow[index % Columns].Translate(new Vector(0, index / Columns * Pitch - offset));

        public Cell[] Visible(double offset, int count)
        {
            var output = new List<Cell>();
            for (var index = 0; index < count; index++)
            {
                var box = Bounds(offset, index);
                var clipped = box.Intersect(Viewport);
                if (clipped.Height >= VisiblePx && clipped.Width >= 30)
                    output.Add(new Cell(index + 1, box, clipped));
            }
            return output.ToArray();
        }
    }

    private static void Require(bool ok, string failure)
    {
        if (!ok) throw new InvalidOperationException(failure);
    }

    private sealed record Cell(long Id, Rect Box, Rect Clip);
    private sealed record Frame(double AtMs, int ExpectedToken, int? ObservedToken, CellResult[]? Cells,
        double RenderStartMs, double BeforeReadMs, double AfterReadMs,
        long RenderStartTicks, long BeforeReadTicks, long AfterReadTicks,
        ColdTileStageProbe.GeometrySample? BeforeRenderGeometry,
        ColdTileStageProbe.GeometrySample? AfterReadGeometry);
    private sealed record ResidentSample(double AtMs, long Ticks, bool AllResident, FrozenBurstResidency.Entry[] Entries);
    private sealed record CellResult(long ExpectedId, string State, int? ObservedId, int X, int Y, byte R, byte G, byte B);
    private sealed record Readiness(double AtMs, long[] WarmIds, long[] UnreadyIds);
    private sealed record Step(int Generation, int Direction, double TargetMs, double InputMs, long InputTicks, double LatenessMs,
        double Offset, double FirstDoneMs, double LaterTargetMs, long[] ExpectedIds, long[] NewIds, long[] NeverVisibleIds,
        Readiness? FirstReadinessBeforeRaster, Readiness FirstReadiness,
        Readiness? LaterReadinessBeforeRaster, Readiness? LaterReadiness, Frame Raw, Frame First, Frame? Later);
}
