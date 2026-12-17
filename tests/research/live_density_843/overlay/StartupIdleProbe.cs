using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.Core;
using Pointer = Avalonia.Input.Pointer;

namespace Lumine.Viewer.Benchmarks;

internal static partial class LiveDensityProbe
{
    public static async Task RunStartupIdleAsync(string root, string output, string? mode)
    {
        Require(mode is "default" or "disabled", "Specify startup prefetch default or disabled.");
        await using var heavy = await HeavyProvider.CreateAsync(root);
        await using var headless = HeadlessUnitTestSession.StartNew(typeof(BenchmarkApplication));
        var result = await headless.Dispatch(() => MeasureStartupIdle(heavy, mode!),
            CancellationToken.None);
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, result);
    }

    private static async Task<object> MeasureStartupIdle(HeavyProvider heavy, string mode)
    {
        var defaults = ViewerOptions.FromResourcePolicy(CoreResourcePolicy.Default);
        var options = mode == "disabled" ? new ViewerOptions
        {
            TileWidth = defaults.TileWidth,
            TileHeight = defaults.TileHeight,
            TileSpacing = defaults.TileSpacing,
            PrefetchRows = 0,
            BackgroundSourceRequestLimit = defaults.BackgroundSourceRequestLimit,
            PrefetchDelay = defaults.PrefetchDelay,
            MetadataPageSize = defaults.MetadataPageSize,
            MetadataPageCacheSize = defaults.MetadataPageCacheSize,
            CursorCheckpointStride = defaults.CursorCheckpointStride,
            CursorCheckpointLimit = defaults.CursorCheckpointLimit,
            DecodedBitmapEntryLimit = defaults.DecodedBitmapEntryLimit,
            DecodedBitmapByteLimit = defaults.DecodedBitmapByteLimit,
            DecodedThumbnailMaxDimension = defaults.DecodedThumbnailMaxDimension
        } : defaults;
        await using var session = new ViewerSession(heavy, heavy, options);
        var viewer = new ThumbnailViewerControl(session, ViewerLayoutMode.Grid, 1);
        var observer = new StartupResidency(viewer, session.BitmapCache);
        var witness = new Border
        {
            Width = 12, Height = 12, Background = Brushes.Lime, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top
        };
        var layout = new Grid();
        layout.Children.Add(viewer);
        layout.Children.Add(witness);
        var window = new Window { Width = 1200, Height = 850, Content = layout };
        using var pointer = new Pointer(Pointer.GetNextFreeId(), PointerType.Mouse, isPrimary: true);
        try
        {
            var peakBytes = 0L;
            var peakEntries = 0;
            ViewerRuntimeDiagnostics Observe()
            {
                var state = viewer.Diagnostics;
                peakBytes = Math.Max(peakBytes, state.DecodedBitmapBytes);
                peakEntries = Math.Max(peakEntries, state.DecodedBitmapEntries);
                Require(state.TileLoadFailures == 0 && state.ThumbnailRequestsFailed == 0,
                    "A source or tile failed.");
                Require(peakBytes <= options.DecodedBitmapByteLimit && peakEntries <= options.DecodedBitmapEntryLimit,
                    "Observed decoded cache exceeds product budgets.");
                return state;
            }

            var beforeWheelEvents = viewer.RoutedWheelEventCount;
            var open = Stopwatch.GetTimestamp();
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var scroller = viewer.GetVisualDescendants().OfType<ScrollViewer>().First();
            var top = Geometry(window, viewer);
            var visibleIds = top.Keys.Order().ToArray();
            var adjacentIds = Enumerable.Range(25, 6).Select(i => (long)i).ToArray();
            Require(viewer.Columns == 6 && visibleIds.SequenceEqual(Enumerable.Range(1, 24).Select(i => (long)i)),
                "Startup geometry must be Grid 1 with IDs 1–24.");
            Require(Math.Abs(scroller.Offset.Y) < .1, "Startup viewport is not at the top.");
            StartupCheckpoint Checkpoint(int goalMs)
            {
                var exact = observer.Capture();
                var state = Observe();
                var lookahead = viewer.LookaheadDiagnostics;
                return new StartupCheckpoint(goalMs, exact.ticks, exact.resident, exact.descriptor_only,
                    state.InFlightThumbnailRequests, state.ActiveBitmapDecodes,
                    state.DecodedBitmapEntries, state.DecodedBitmapBytes, lookahead,
                    adjacentIds.Where(id => viewer.IsAssetReady(id - 1)).ToArray());
            }

            var firstResident = new Dictionary<long, StartupFirstObservation>();
            int[] goals = [0, 200, 500, 1500, 5000, 10000];
            var checkpoints = new List<StartupCheckpoint>();
            var previousTicks = open;
            double maxIntervalMs = 0;
            long? ready = null;
            var firstViewportRaster = 0L;
            for (int i = 0; i < goals.Length;)
            {
                Dispatcher.UIThread.RunJobs();
                Require(viewer.RoutedWheelEventCount == beforeWheelEvents && Math.Abs(scroller.Offset.Y) < .1,
                    "Gesture or viewport shift before startup idle sample.");
                var sample = Checkpoint(goals[i]);
                maxIntervalMs = Math.Max(maxIntervalMs,
                    Stopwatch.GetElapsedTime(previousTicks, sample.ticks).TotalMilliseconds);
                foreach (long id in sample.resident_ids)
                    firstResident.TryAdd(id, new StartupFirstObservation(id, previousTicks, sample.ticks));
                previousTicks = sample.ticks;
                if (viewer.ViewportReadiness is { VisibleTiles: > 0, UnreadyTiles: 0 })
                {
                    ready ??= Stopwatch.GetTimestamp();
                    if (firstViewportRaster == 0)
                    {
                        var first = Snapshot(window);
                        var readyRaster = Audit(first, top, visibleIds, null, null);
                        if (readyRaster.blank.Count + readyRaster.wrong.Count + readyRaster.unknown.Count == 0)
                            firstViewportRaster = Stopwatch.GetTimestamp();
                    }
                }
                if (Stopwatch.GetElapsedTime(open, sample.ticks).TotalMilliseconds >= goals[i])
                {
                    checkpoints.Add(sample);
                    ++i;
                }
                if (i < goals.Length)
                    await Task.Delay((int)Math.Max(1, Math.Min(30, goals[i] - Ms(open))));
            }
            var preInput = checkpoints[^1];
            Require(preInput.pending == 0 && preInput.active_decodes == 0,
                "Unexpected active source or decoder after 10 s idle without a gesture.");
            Require(ready != null && firstViewportRaster != 0, "Startup did not reach an ID-correct visible raster.");
            Require(Geometry(window, viewer).Keys.Order().SequenceEqual(visibleIds),
                "Startup changed the set of visible IDs.");

            // No screenshot writes, public cache TryAcquire or application seek
            // before the first real routed notch. Reading the map does not pin.
            var point = scroller.TranslatePoint(
                new Point(scroller.Bounds.Width / 2, scroller.Bounds.Height / 2), window)
                ?? throw new InvalidOperationException("Missing startup wheel point.");
            var target = window.InputHitTest(point) as InputElement
                ?? throw new InvalidOperationException("Missing startup wheel target.");
            witness.Background = Brushes.Magenta;
            var attachedBefore = adjacentIds.Where(id => viewer.IsAssetReady(id - 1)).ToArray();
            var exactBefore = observer.Capture();
            var input = Stopwatch.GetTimestamp();
            target.RaiseEvent(new PointerWheelEventArgs(target, pointer, window,
                point, 0, new PointerPointProperties(), KeyModifiers.None, new Vector(0, -1)));
            var moved = scroller.Offset.Y;
            Require(viewer.RoutedWheelEventCount == beforeWheelEvents + 1 &&
                    viewer.CurrentScrollIntentDirection == 1 && Math.Abs(moved - 50) < 1,
                "First real wheel notch did not move Grid 1 by 50 pixels.");
            Shot frame;
            long[] logicalUnreadyAtCapture = [];
            var passes = 0;
            do
            {
                Dispatcher.UIThread.RunJobs();
                logicalUnreadyAtCapture = adjacentIds.Where(id => !viewer.IsAssetReady(id - 1)).ToArray();
                frame = Snapshot(window);
                ++passes;
            } while (!frame.Witness(true) && passes < 3);
            Require(frame.Witness(true), "Stale post-input raster.");
            var firstTicks = Stopwatch.GetTimestamp();
            var exposed = Geometry(window, viewer);
            var expected = exposed.Keys.Except(visibleIds).Order().ToArray();
            Require(expected.SequenceEqual(adjacentIds), "First gesture did not expose the exact next full row.");
            var firstRaster = Audit(frame, exposed, adjacentIds, null, null);
            var logicalUnready = adjacentIds.Where(id => !viewer.IsAssetReady(id - 1)).ToArray();
            long? logicalReady = null;
            witness.Background = Brushes.Lime;
            AuditResult settledRaster;
            for (;;)
            {
                Dispatcher.UIThread.RunJobs();
                Observe();
                if (viewer.ViewportReadiness is { VisibleTiles: > 0, UnreadyTiles: 0 })
                {
                    logicalReady ??= Stopwatch.GetTimestamp();
                    var boxes = Geometry(window, viewer);
                    Require(boxes.Keys.Order().SequenceEqual(exposed.Keys.Order()), "Viewport shifted after first notch.");
                    var later = Snapshot(window);
                    if (later.Witness(false))
                    {
                        settledRaster = Audit(later, boxes, adjacentIds, null, null);
                        if (settledRaster.blank.Count + settledRaster.wrong.Count + settledRaster.unknown.Count == 0
                            || Ms(input) >= 10000)
                            break;
                    }
                }
                Require(Ms(input) < 10000, "First-gesture viewport failed to settle within 10 s.");
                await Task.Delay(2);
            }
            var settledTicks = Stopwatch.GetTimestamp();
            var warmIds = adjacentIds.Where(id => viewer.GetReadyTileTiming(id - 1) is { WarmBitmap: true }).ToArray();
            Require(warmIds.All(exactBefore.resident.Contains),
                "A purported warm bitmap lacked exact pre-input residency; timing boundary ambiguous.");

            // #788's post-scroll 10s gate is in addition to the startup idle observation.
            var remainder = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(input);
            if (remainder > TimeSpan.Zero) await Task.Delay(remainder);
            while (Ms(input) < 10000) await Task.Delay(1);
            Dispatcher.UIThread.RunJobs();
            var drain = Observe();
            Require(drain.InFlightThumbnailRequests == 0 && drain.ActiveBitmapDecodes == 0,
                "Unexpected active source or decoder after the 10 s post-wheel idle gate.");

            return new
            {
                scope = "headless-skia-startup-v1", mode, columns = viewer.Columns,
                prefetch_rows = options.PrefetchRows, open_ticks = open,
                ready_ticks = ready.GetValueOrDefault(), first_correct_viewport_ticks = firstViewportRaster,
                observed_max_sample_gap_ms = maxIntervalMs,
                initial_ids = visibleIds, adjacent_ids = adjacentIds, checkpoints,
                first_resident = firstResident.Values.OrderBy(r => r.id).ToArray(),
                pre_input_sample_ticks = exactBefore.ticks, pre_input_adjacent_attached_ready_ids = attachedBefore,
                pre_input_resident_ids = exactBefore.resident,
                pre_input_descriptor_only_ids = exactBefore.descriptor_only,
                input_ticks = input, moved_px = moved, passes,
                first_frame_ticks = firstTicks, first_frame = firstRaster,
                logical_unready_at_capture_ids = logicalUnreadyAtCapture,
                logical_unready_ids = logicalUnready, ready_after_input_ticks = logicalReady,
                settled_frame = settledRaster, settled_ticks = settledTicks,
                warm_ids = warmIds, peak_entries = peakEntries, peak_bytes = peakBytes,
                cap_entries = options.DecodedBitmapEntryLimit, cap_bytes = options.DecodedBitmapByteLimit,
                peak_decodes = drain.PeakConcurrentBitmapDecodes, idle_ms = Ms(input),
                idle_pending = drain.InFlightThumbnailRequests, idle_active_decodes = drain.ActiveBitmapDecodes,
                provider = heavy.Diagnostics
            };
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private sealed record StartupFirstObservation(long id, long prior_sample_ticks, long observed_ticks);
    private sealed record StartupCheckpoint(int target_ms, long ticks, long[] resident_ids,
        long[] descriptor_only_ids, int pending, int active_decodes, int entries, long bytes,
        ViewerLookaheadDiagnostics lookahead, long[] adjacent_attached_ready_ids);

    // Exact observation for this pinned code, not a product SDK. Descriptors
    // are UI-owned, and bitmap entries are read under their own cache lock.
    // Fail closed on field/shape drift. Never acquire, reorder, or pin a cache entry.
    private sealed class StartupResidency
    {
        private readonly object _gate;
        private readonly IDictionary _descriptors;
        private readonly IDictionary _entries;
        private readonly PropertyInfo _identity;
        private readonly PropertyInfo _asset;

        public StartupResidency(ThumbnailViewerControl viewer, DecodedBitmapCache cache)
        {
            _gate = Field(cache, "_gate");
            _descriptors = (IDictionary)Field(viewer, "_warmPresentations");
            _entries = (IDictionary)Field(cache, "_entries");
            var descriptorType = _descriptors.GetType().GetGenericArguments()[1];
            _identity = descriptorType.GetProperty("CacheIdentity")
                ?? throw new InvalidOperationException("Expected warm descriptor identity.");
            _asset = descriptorType.GetProperty("Asset")
                ?? throw new InvalidOperationException("Expected warm descriptor asset.");
        }

        public (long ticks, long[] resident, long[] descriptor_only) Capture()
        {
            if (!Dispatcher.UIThread.CheckAccess()) throw new InvalidOperationException("Expected UI snapshot.");
            long ticks;
            var resident = new List<long>(_descriptors.Count);
            var descriptorOnly = new List<long>();
            lock (_gate)
            {
                ticks = Stopwatch.GetTimestamp();
                foreach (DictionaryEntry item in _descriptors)
                {
                    var asset = (ViewerAsset)_asset.GetValue(item.Value)!;
                    Require(asset.Id == (long)item.Key + 1, "Unexpected warm descriptor ID.");
                    var key = (string)_identity.GetValue(item.Value)!;
                    (_entries.Contains(key) ? resident : descriptorOnly).Add(asset.Id);
                }
            }
            resident.Sort();
            descriptorOnly.Sort();
            return (ticks, resident.ToArray(), descriptorOnly.ToArray());
        }

        private static object Field(object instance, string name) =>
            instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(instance)
            ?? throw new InvalidOperationException($"Expected pinned field {name}.");
    }
}

