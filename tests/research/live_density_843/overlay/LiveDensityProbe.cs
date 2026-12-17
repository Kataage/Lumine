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

// Standalone Viewer diagnostic: not the NativeAOT app, a GPU-present
// fence, a release qualification or a replacement for the #634 gates.
internal static partial class LiveDensityProbe
{
    public static async Task RunAsync(string root, string output, string? mode, string? dwell,
        string? warm, bool prepare, bool verify)
    {
        if (verify)
        {
            await HeavyProvider.VerifyAsync(root);
            return;
        }
        await using var heavy = await HeavyProvider.CreateAsync(root);
        if (prepare)
            return;
        Require(mode is "fixed" or "switch" && dwell is "0" or "200" && warm is "0" or "1",
            "Specify switch/fixed, 0/200 dwell and 0/1 warm.");
        await using var headless = HeadlessUnitTestSession.StartNew(typeof(BenchmarkApplication));
        var result = await headless.Dispatch(() => Measure(heavy, mode!, dwell == "0" ? 0 : 200, warm == "1"),
            CancellationToken.None);
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, result);
    }

    private static async Task<object> Measure(HeavyProvider heavy, string mode, int dwell, bool warm)
    {
        var options = ViewerOptions.FromResourcePolicy(CoreResourcePolicy.Default);
        await using var session = new ViewerSession(heavy, heavy, options);
        var viewer = new ThumbnailViewerControl(session, ViewerLayoutMode.Grid, mode == "switch" ? 0 : 1);
        var witness = new Border
        {
            Width = 12, Height = 12, Background = Brushes.Lime, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
        };
        var body = new Grid();
        body.Children.Add(viewer);
        body.Children.Add(witness);
        var window = new Window { Width = 1200, Height = 850, Content = body };
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        var peakBytes = 0L;
        var peakEntries = 0;
        var lastInput = 0L;
        void Observe()
        {
            var state = viewer.Diagnostics;
            peakBytes = Math.Max(peakBytes, state.DecodedBitmapBytes);
            peakEntries = Math.Max(peakEntries, state.DecodedBitmapEntries);
            Require(state.TileLoadFailures == 0 && state.ThumbnailRequestsFailed == 0,
                "A visible tile or source failed.");
        }

        async Task WaitForReady()
        {
            long t = Stopwatch.GetTimestamp();
            for (;;)
            {
                Dispatcher.UIThread.RunJobs();
                Observe();
                if (viewer.ViewportReadiness is { VisibleTiles: > 0, UnreadyTiles: 0 })
                    return;
                Require(Ms(t) < 10000, "Timed out waiting for actual visible tiles.");
                await Task.Delay(2);
            }
        }

        try
        {
            var startTicks = Stopwatch.GetTimestamp();
            window.Show();
            await WaitForReady();
            var firstMs = Ms(startTicks);
            var pre = Geometry(window, viewer);
            var preColumns = viewer.Columns;
            Require(preColumns == (mode == "switch" ? 9 : 6), "Unexpected initial columns.");
            var before = Snapshot(window);
            ValidateFullyVisible(before, pre);
            var rebindTicks = Stopwatch.GetTimestamp();
            if (mode == "switch")
                viewer.SetLayout(ViewerLayoutMode.Grid, 1);
            var syncMs = Ms(rebindTicks);
            Dispatcher.UIThread.RunJobs();
            var rebound = Snapshot(window);
            var rebindUnready = viewer.ViewportReadiness.UnreadyTiles;
            var remapped = Geometry(window, viewer);
            Require(viewer.Columns == 6 && remapped.Count >= 18 && remapped.ContainsKey(1),
                "Wrong Grid 1 anchor or row count.");
            var firstRebind = Audit(rebound, remapped, remapped.Keys.ToArray(), null, null);
            await WaitForReady();
            var rebindReady = Ms(rebindTicks);
            var scroller = viewer.GetVisualDescendants().OfType<ScrollViewer>().First();
            var top = Geometry(window, viewer);
            var reference = Snapshot(window);
            ValidateFullyVisible(reference, top);
            Require(Math.Abs(scroller.Offset.Y) < 1, "Expected top anchor.");
            int[] route = [1, 1, 1, 1, 1, 1, -1, -1, -1, -1, -1, -1];
            async Task<List<Step>> Traverse()
            {
                var steps = new List<Step>();
                var previous = top;
                foreach (var direction in route)
                {
                    var point = scroller.TranslatePoint(
                        new Point(scroller.Bounds.Width / 2, scroller.Bounds.Height / 2), window)
                        ?? throw new InvalidOperationException("Missing wheel point.");
                    var target = window.InputHitTest(point) as InputElement
                        ?? throw new InvalidOperationException("Missing wheel target.");
                    var offset = scroller.Offset.Y;
                    var events = viewer.RoutedWheelEventCount;
                    var magenta = steps.Count % 2 == 0;
                    witness.Background = magenta ? Brushes.Magenta : Brushes.Lime;
                    lastInput = Stopwatch.GetTimestamp();
                    target.RaiseEvent(new PointerWheelEventArgs(target, pointer, window,
                        point, 0, new PointerPointProperties(), KeyModifiers.None, new Vector(0, -direction)));
                    var moved = scroller.Offset.Y - offset;
                    Require(viewer.RoutedWheelEventCount == events + 1 &&
                            viewer.CurrentScrollIntentDirection == direction && Math.Abs(moved - direction*50) < 1,
                        "Routed wheel did not move one notch in the expected direction.");
                    var passes = 0;
                    Shot frame;
                    do
                    {
                        Dispatcher.UIThread.RunJobs();
                        frame = Snapshot(window);
                        ++passes;
                    } while (!frame.Witness(magenta) && passes < 3);
                    Require(frame.Witness(magenta), "Stale raster after wheel dispatch.");
                    var first = Ms(lastInput);
                    var current = Geometry(window, viewer);
                    long[] expected = current.Keys.Except(previous.Keys).Order().ToArray();
                    long[] unready = expected.Where(id => !viewer.IsAssetReady(id - 1)).ToArray();
                    var audit = Audit(frame, current, expected, reference, top);
                    await WaitForReady();
                    var settledFrame = Snapshot(window);
                    var settled = Ms(lastInput);
                    var final = Geometry(window, viewer);
                    Require(current.Keys.Order().SequenceEqual(final.Keys.Order()), "Unstable viewport geometry.");
                    var after = Audit(settledFrame, final, expected, reference, top);
                    long[] hits = expected.Where(id =>
                        viewer.GetReadyTileTiming(id - 1) is { WarmBitmap: true }).ToArray();
                    steps.Add(new Step(direction, lastInput, moved, passes, first, expected, hits,
                        unready, audit.blank, audit.wrong, audit.unknown, settled, after.blank, after.wrong, after.unknown));
                    previous = final;
                }
                foreach (var sign in new[] { 1, -1 })
                    Require(steps.Where(x => x.direction == sign).Sum(x => x.expected_ids.Length) >= viewer.Columns,
                        "Wheel route did not expose a whole new row in each direction.");
                Require(Math.Abs(scroller.Offset.Y) < 1, "Wheel reversal did not return to the top.");
                return steps;
            }

            // Prime with the same route in the same session, never a fabricated cache hit.
            var priming = warm ? await Traverse() : null;
            var readyTicks = Stopwatch.GetTimestamp();
            if (dwell > 0)
                await Task.Delay(dwell);
            var measured = await Traverse();
            var idle = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(lastInput);
            if (idle > TimeSpan.Zero)
                await Task.Delay(idle);
            while (Ms(lastInput) < 10000)
                await Task.Delay(1);
            Dispatcher.UIThread.RunJobs();
            Observe();
            var drained = viewer.Diagnostics;
            return new
            {
                width = 1200, height = 850, min_visible_px = 24, mode, dwell_ms = dwell, warm, columns = viewer.Columns, pre_columns = preColumns,
                start_ticks = startTicks, first_viewport_ms = firstMs, initial_ids = pre.Keys.Order().ToArray(),
                rebind_ticks = rebindTicks, rebind_sync_ms = syncMs, rebind_ready_ms = rebindReady,
                rebind_unready = rebindUnready, rebind_first = firstRebind, post_ids = top.Keys.Order().ToArray(),
                ready_ticks = readyTicks, priming, steps = measured,
                cache_entry_limit = options.DecodedBitmapEntryLimit, cache_bytes_limit = options.DecodedBitmapByteLimit,
                peak_bytes = peakBytes, peak_entries = peakEntries, peak_decodes = drained.PeakConcurrentBitmapDecodes,
                pending = drained.InFlightThumbnailRequests, active_decodes = drained.ActiveBitmapDecodes,
                idle_ms = Ms(lastInput), provider = heavy.Diagnostics
            };
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Require(bool ok, string reason)
    {
        if (!ok) throw new InvalidOperationException(reason);
    }

    private static double Ms(long ticks) => Stopwatch.GetElapsedTime(ticks).TotalMilliseconds;

    // Infer expected IDs from the actual virtual row container and column,
    // independently of whichever asset supplied its Image bitmap.
    private static Dictionary<long, Rect> Geometry(Window window, ThumbnailViewerControl viewer)
    {
        var rows = viewer.GetVisualDescendants().OfType<ListBox>().Single();
        var panel = rows.GetVisualDescendants().OfType<ScrollViewer>().First();
        var origin = panel.TranslatePoint(default, window)!.Value;
        var viewport = new Rect(origin, panel.Viewport);
        var cells = new Dictionary<long, Rect>();
        foreach (var row in rows.GetRealizedContainers())
        {
            var rowIndex = rows.IndexFromContainer(row);
            Require(rowIndex >= 0, "Detached row.");
            var column = 0;
            foreach (var image in row.GetVisualDescendants().OfType<Avalonia.Controls.Image>())
            {
                var grid = image.FindAncestorOfType<Grid>()!;
                var box = new Rect(grid.TranslatePoint(default, window)!.Value, grid.Bounds.Size);
                var id = rowIndex * viewer.Columns + ++column;
                // Ignore sub-24px slivers until a meaningful image area enters; keep every raw notch.
                if (box.Intersect(viewport).Height >= 24 && box.Width > 0)
                    cells.Add(id, box);
            }
            Require(column == viewer.Columns, $"Expected {viewer.Columns} cells, got {column}.");
        }
        Require(cells.Count > 0, "Missing visible geometry.");
        return cells;
    }

    private static Shot Snapshot(Window window)
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        using var frame = window.GetLastRenderedFrame()
            ?? throw new InvalidOperationException("Missing Skia raster.");
        using var fb = frame.Lock();
        var rgba = fb.Format == PixelFormat.Rgba8888;
        Require(rgba || fb.Format == PixelFormat.Bgra8888, "Unsupported pixel format.");
        var data = new byte[fb.Size.Height * fb.RowBytes];
        Marshal.Copy(fb.Address, data, 0, data.Length);
        Require(fb.Size.Width == 1200 && fb.Size.Height == 850, "Unexpected headless DPI.");
        return new Shot(fb.Size.Width, fb.Size.Height, fb.RowBytes, rgba, data);
    }

    private sealed record Shot(int Width, int Height, int Stride, bool Rgba, byte[] Data)
    {
        public (byte R, byte G, byte B) Pixel(int x, int y)
        {
            Require(x >= 0 && x < Width && y >= 0 && y < Height, "Sample outside framebuffer.");
            int i = y * Stride + 4 * x;
            return (Data[i + (Rgba ? 0 : 2)], Data[i + 1], Data[i + (Rgba ? 2 : 0)]);
        }
        public bool Witness(bool magenta) => Pixel(Width - 6, 6) == (magenta ? (255, 0, 255) : (0, 255, 0));
    }

    private static bool Near((byte R, byte G, byte B) actual, (byte R, byte G, byte B) expected, int tolerance) =>
        Math.Abs(actual.R - expected.R) <= tolerance && Math.Abs(actual.G - expected.G) <= tolerance &&
        Math.Abs(actual.B - expected.B) <= tolerance;

    private static void ValidateFullyVisible(Shot shot, Dictionary<long, Rect> cells)
    {
        foreach (var (id, box) in cells)
        {
            if (box.Y >= 0 && box.Bottom <= shot.Height)
            {
                var pixel = shot.Pixel((int)box.Center.X, (int)box.Y + 20);
                Require(Near(pixel, HeavyProvider.ExpectedRgb(id), 10),
                    $"Missing initial ID {id} at {box}, got {pixel}.");
            }
        }
    }

    private static AuditResult Audit(Shot shot, Dictionary<long, Rect> boxes, long[] expected,
        Shot? reference, Dictionary<long, Rect>? top)
    {
        List<long> blank = [], wrong = [], unknown = [];
        foreach (long id in expected)
        {
            var box = boxes[id];
            var y = (int)Math.Max(16, box.Y + 10);
            if (y >= Math.Min(box.Bottom - 3, shot.Height - 12))
            {
                unknown.Add(id);
                continue;
            }
            // On reversal only the bottom caption gradient may be visible.
            // Compare this exact location to its pre-input raster whose ID
            // was independently verified above; do not treat dark text as blank.
            var caption = y >= box.Bottom - 74;
            var x = caption ? (int)box.Right - 30 : (int)box.Center.X;
            var pixel = shot.Pixel(x, y);
            if (caption)
            {
                Require(reference != null && top != null && top.ContainsKey(id),
                    "Masked row lacks an ID-verified reference.");
                var originalY = (int)Math.Round(top![id].Y + y - box.Y);
                var sample = reference!.Pixel(x, originalY);
                Require(sample.B > 32 && top.Where(kv => kv.Key != id && kv.Value.Y == top[id].Y)
                    .All(kv => !Near(sample, reference.Pixel((int)kv.Value.Right - 30, originalY), 6)),
                    $"Ambiguous caption reference ID {id}: {sample}.");
                if (Near(pixel, sample, 3)) continue;
                if (pixel.B <= 32 && pixel.R <= 32 && pixel.G <= 32) blank.Add(id);
                else if (top.Where(kv => kv.Key != id && kv.Value.Y == top[id].Y)
                    .Any(kv => Near(pixel, reference.Pixel((int)kv.Value.Right - 30, originalY), 3))) wrong.Add(id);
                else unknown.Add(id);
            }
            else if (!Near(pixel, HeavyProvider.ExpectedRgb(id), 10))
            {
                if (pixel.B <= 32 && pixel.R <= 32 && pixel.G <= 32) blank.Add(id);
                else if (Enumerable.Range(1, 96).Any(other => other != id &&
                    Near(pixel, HeavyProvider.ExpectedRgb(other), 10))) wrong.Add(id);
                else unknown.Add(id);
            }
        }
        return new AuditResult(blank, wrong, unknown);
    }

    private sealed record AuditResult(List<long> blank, List<long> wrong, List<long> unknown);
    private sealed record Step(int direction, long input_ticks, double moved_px, int passes, double first_ms,
        long[] expected_ids, long[] warm_ids, long[] logical_unready_ids, List<long> blank_ids,
        List<long> wrong_ids, List<long> unknown_ids, double settled_ms,
        List<long> settled_blank_ids, List<long> settled_wrong_ids, List<long> settled_unknown_ids);
}
