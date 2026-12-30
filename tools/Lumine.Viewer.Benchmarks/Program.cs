using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.Diagnostics;
using Lumine.Image;
using Lumine.Library;
using Lumine.Viewer;
using NetVips;

namespace Lumine.Viewer.Benchmarks;

internal static class Program
{
    public static async Task Main(string[] args)
    {
        var output = ReadOption(args, "--output")
            ?? Path.Combine("artifacts", "benchmarks", "viewer-100000.json");

        var captureFrameOutput = ReadOption(args, "--frame-output");
        if (captureFrameOutput is not null
            && !captureFrameOutput.EndsWith(
                ".png", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                "--frame-output requires a .png path.");
        }

        var wheelEvidenceDir = ReadOption(args, "--wheel-evidence-dir");
        var rawWheelEvidenceDir = ReadOption(
            args, "--unflushed-wheel-evidence-dir");
        var wheelSequenceEvidenceDir = ReadOption(
            args, "--wheel-sequence-evidence-dir");
        if (wheelSequenceEvidenceDir is not null
            && string.IsNullOrWhiteSpace(wheelSequenceEvidenceDir))
        {
            throw new ArgumentException(
                "--wheel-sequence-evidence-dir requires an output directory.");
        }

        // The opt-in sequence test can exercise the SAME routed 10-event
        // probe against Grid or List and all three density settings. It
        // does not modify default Viewer benchmark behavior.
        var sequenceLayoutText =
            ReadOption(args, "--wheel-sequence-layout") ?? "grid";
        if (wheelSequenceEvidenceDir is null
            && args.Contains("--wheel-sequence-layout"))
        {
            throw new ArgumentException(
                "--wheel-sequence-layout requires --wheel-sequence-evidence-dir.");
        }

        var sequenceLayout = sequenceLayoutText.ToLowerInvariant() switch
        {
            "grid" => ViewerLayoutMode.Grid,
            "list" => ViewerLayoutMode.List,
            _ => throw new ArgumentException(
                "--wheel-sequence-layout must be grid or list.")
        };
        var sequenceDensityText =
            ReadOption(args, "--wheel-sequence-density") ?? "1";
        if (wheelSequenceEvidenceDir is null
            && args.Contains("--wheel-sequence-density"))
        {
            throw new ArgumentException(
                "--wheel-sequence-density requires --wheel-sequence-evidence-dir.");
        }

        if (!int.TryParse(sequenceDensityText,
                NumberStyles.None, CultureInfo.InvariantCulture,
                out var sequenceDensity)
            || sequenceDensity is < 0 or > 2)
        {
            throw new ArgumentException(
                "--wheel-sequence-density must be an integer 0, 1 or 2.");
        }
        // This is an independently invoked input/raster diagnostic, NOT
        // part of the accepted direct-offset timing benchmark.
        if (wheelEvidenceDir is not null
            && string.IsNullOrWhiteSpace(wheelEvidenceDir))
        {
            throw new ArgumentException(
                "--wheel-evidence-dir must name an output directory.");
        }

        var countText = ReadOption(args, "--count") ?? "100000";
        if (!long.TryParse(
                countText,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var count)
            || count <= 0)
        {
            throw new ArgumentException("--count must be a positive integer.");
        }

        // Isolated directional diagnostic; defaults retain the original acceptance workload.
        var settledDirection = ReadOption(args, "--settled-probe-direction") ?? "forward";
        if (settledDirection is not ("forward" or "reverse"))
        {
            throw new ArgumentException("--settled-probe-direction must be forward or reverse.");
        }

        var settledDwellText = ReadOption(args, "--settled-dwell-ms") ?? "200";
        if (!int.TryParse(settledDwellText, NumberStyles.None, CultureInfo.InvariantCulture,
                out var settledDwell) || settledDwell is < 0 or > 2000)
        {
            throw new ArgumentException("--settled-dwell-ms must be 0 to 2000.");
        }

        var traceSettled = args.Contains("--settled-probe-direction", StringComparer.Ordinal)
            || args.Contains("--settled-dwell-ms", StringComparer.Ordinal);
        var productBudget = args.Contains("--settled-product-budget", StringComparer.Ordinal);
        if (productBudget && !traceSettled) throw new ArgumentException("Product budget is diagnostic-only.");

        var prefetchRowsText = ReadOption(args, "--prefetch-rows") ?? "1";
        if (!int.TryParse(
                prefetchRowsText,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var prefetchRows)
            || prefetchRows is < 0 or > 8)
        {
            throw new ArgumentException(
                "--prefetch-rows must be an integer from 0 to 8.");
        }

        var tempRoot = Path.Combine(
            Path.GetTempPath(),
            $"lumine-viewer-benchmark-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var thumbnailPaths = CreateThumbnailFixtures(tempRoot, 96);

        var recorder = new BenchmarkRecorder();
        long peakWorkingSetBytes = 0;
        long peakAdditionalWorkingSetBytes = 0;
        var maxRealizedRows = 0;
        var maxAttachedTiles = 0;
        var maxReadyTiles = 0;
        var maxDecodedBitmapEntries = 0;
        long maxDecodedBitmapBytes = 0;
        RenderedFrameTileAudit? renderedFrameAudit = null;
        RenderedFrameTileAudit? firstWheelAudit = null;
        RenderedFrameTileAudit? fourthWheelAudit = null;
        long routedWheelEventCount = 0;
        // Phase checkpoints identify unnecessary work without changing
        // thumbnail scheduling or resource acceptance thresholds.
        ViewerSourcePriorityDiagnostics priorityAfterInitialViewport = default;
        ViewerSourcePriorityDiagnostics priorityAfterColdSmallScroll = default;
        ViewerSourcePriorityDiagnostics priorityAfterFastSeek = default;
        ViewerSourcePriorityDiagnostics priorityAfterSettledSmallScroll = default;
        ViewerSourcePriorityDiagnostics priorityBeforeRoutedWheel = default;
        ViewerSourcePriorityDiagnostics priorityAfterRoutedWheel = default;
        ViewerSourcePriorityDiagnostics priorityFinal = default;
        long requestsAfterInitialViewport = 0;
        long requestsAfterColdSmallScroll = 0;
        long requestsAfterFastSeek = 0;
        long requestsAfterSettledSmallScroll = 0;
        long requestsBeforeRoutedWheel = 0;
        long requestsAfterRoutedWheel = 0;
        long cancelledBeforeRoutedWheel = 0;
        long cancelledAfterRoutedWheel = 0;
        double firstWheelOffsetDelta = 0;
        double fourthWheelOffsetDelta = 0;
        var priorWheelScrollIntent = 0;
        var firstWheelScrollIntent = 0;
        var fourthWheelScrollIntent = 0;
        UnflushedRoutedWheelFrameEvidence? rawWheelEvidence = null;
        RoutedWheelSequenceEvidence? wheelSequenceEvidence = null;
        var maxConcurrentBitmapDecodes = 0;
        ViewerRuntimeDiagnostics finalDiagnostics = default;
        ViewerTileReadinessDiagnostics finalTileReadiness = default;
        ScrollProbeResult forwardWheel = default;
        ScrollProbeResult reverseWheel = default;
        ScrollProbeResult settledForwardWheel = default;
        ViewerLookaheadDiagnostics beforeSettledDwell = default;
        ViewerLookaheadDiagnostics afterSettledDwell = default;
        ViewerLookaheadDiagnostics afterSettledScroll = default;
        long settledLastVisibleAssetIndex = -1;
        var finalColumns = 0;
        long cursorEndSeekPages = 0;
        long cursorRandomSeekPages = 0;
        var cursorCachedPages = 0;
        var cursorCheckpoints = 0;

        try
        {
            await using var headless = HeadlessUnitTestSession.StartNew(typeof(BenchmarkApplication));
            var peak = PeakWorkingSetMonitor.Start();

            await headless.Dispatch(
                async () =>
                {
                    VerifyThumbnailFixture(thumbnailPaths[0]);
                    var thumbnailProvider = new DelayedBenchmarkThumbnailProvider(
                        thumbnailPaths,
                        TimeSpan.FromMilliseconds(12));

                    await using var session = new ViewerSession(
                        new FixtureAssetProvider(count),
                        thumbnailProvider,
                        new ViewerOptions
                        {
                            TileWidth = 160,
                            TileHeight = 190,
                            TileSpacing = 8,
                            PrefetchRows = prefetchRows,
                            DecodedBitmapEntryLimit = productBudget
                                ? Lumine.Core.CoreResourcePolicy.Default.DecodedThumbnailEntryLimit : 64,
                            DecodedBitmapByteLimit = productBudget
                                ? Lumine.Core.CoreResourcePolicy.Default.DecodedThumbnailByteLimit : 32L * 1024 * 1024
                        });

                    var viewer = new ThumbnailViewerControl(
                        session,
                        wheelSequenceEvidenceDir is null
                            ? ViewerLayoutMode.Grid
                            : sequenceLayout,
                        wheelSequenceEvidenceDir is null
                            ? 1
                            : sequenceDensity);
                    // Only the opt-in #634 diagnostic gets a compositor
                    // witness pixel: identical blue fixture rows can produce
                    // byte-identical PNGs despite a genuine redraw.
                    Border? rasterWitness = null;
                    Control windowContent = viewer;
                    if (rawWheelEvidenceDir is not null)
                    {
                        rasterWitness = new Border
                        {
                            Width = 16,
                            Height = 16,
                            Background = Avalonia.Media.Brushes.Lime,
                            HorizontalAlignment =
                                Avalonia.Layout.HorizontalAlignment.Right,
                            VerticalAlignment =
                                Avalonia.Layout.VerticalAlignment.Top,
                            IsHitTestVisible = false
                        };
                        var diagnosticOverlay = new Grid();
                        diagnosticOverlay.Children.Add(viewer);
                        diagnosticOverlay.Children.Add(rasterWitness);
                        windowContent = diagnosticOverlay;
                    }

                    var window = new Window
                    {
                        Width = 1200,
                        Height = 800,
                        Content = windowContent
                    };

                    using (recorder.Measure(CoreMetricNames.ViewerFirstPaint))
                    {
                        window.Show();
                        await WaitForRealizationAsync(viewer);
                    }

                    Observe(viewer);

                    using (recorder.Measure(CoreMetricNames.ViewerFirstViewportReady))
                    {
                        await WaitForViewportReadyAsync(viewer);
                    }

                    Observe(viewer);
                    requestsAfterInitialViewport =
                        viewer.Diagnostics.ThumbnailRequests;
                    priorityAfterInitialViewport =
                        session.SourceRequestsByPriority;

                    // Standalone wheel burst/reversal: exclude all forty
                    // synthetic far seeks and the other raster probes.
                    if (wheelSequenceEvidenceDir is not null)
                    {
                        viewer.ScrollToAsset(
                            Math.Min(count - 1, count / 2 + 3107));
                        Dispatcher.UIThread.RunJobs();
                        await WaitForViewportReadyAsync(viewer);
                        await Task.Delay(200);
                        Dispatcher.UIThread.RunJobs();
                        wheelSequenceEvidence =
                            RoutedWheelSequenceFrameProbe.Capture(
                                window, viewer,
                                Path.GetFullPath(wheelSequenceEvidenceDir));
                        Observe(viewer);
                        finalColumns = viewer.Columns;
                        window.Close();
                        await WaitForViewerIdleAsync(session);
                        finalDiagnostics = viewer.Diagnostics;
                        finalTileReadiness = viewer.TileReadiness;
                        Console.WriteLine(
                            "Wheel burst/reverse: "
                            + $"steps={wheelSequenceEvidence.Value.Steps}, "
                            + $"switches={wheelSequenceEvidence.Value.DirectionChanges}, "
                            + $"immediate unready max={wheelSequenceEvidence.Value.MaxImmediateUnready}, "
                            + $"first-raster unready max={wheelSequenceEvidence.Value.MaxRenderedUnready}, "
                            + $"min changed gallery samples={wheelSequenceEvidence.Value.MinChangedSamples}, "
                            + $"max dispatcher passes={wheelSequenceEvidence.Value.MaxPasses}, "
                            + $"new source requests={wheelSequenceEvidence.Value.NewSourceRequests}, "
                            + $"total requests={finalDiagnostics.ThumbnailRequests}.");
                        return 0;
                    }

                    // One row per small offset change reproduces normal
                    // browsing more closely than the legacy 40 random
                    // ScrollToAsset jumps. Capture both cold and reverse
                    // navigation, including first-frame blank tiles.
                    forwardWheel =
                        await MeasureSmallScrollAsync(
                            viewer,
                            reverse: false);
                    reverseWheel =
                        await MeasureSmallScrollAsync(
                            viewer,
                            reverse: true);
                    Observe(viewer);
                    requestsAfterColdSmallScroll =
                        viewer.Diagnostics.ThumbnailRequests;
                    priorityAfterColdSmallScroll =
                        session.SourceRequestsByPriority;

                    using (recorder.Measure(CoreMetricNames.ViewerFastScrollRefresh))
                    {
                        const int jumps = 40;
                        for (var jump = 0; jump < jumps; jump++)
                        {
                            var fraction = jump / (double)(jumps - 1);
                            var index = Math.Min(
                                count - 1,
                                (long)Math.Round((count - 1) * fraction));

                            viewer.ScrollToAsset(index);
                            Dispatcher.UIThread.RunJobs();
                            Observe(viewer);
                            await Task.Delay(1);
                        }

                        await WaitForViewportReadyAsync(viewer);
                        Observe(viewer);
                    }
                    requestsAfterFastSeek =
                        viewer.Diagnostics.ThumbnailRequests;
                    priorityAfterFastSeek =
                        session.SourceRequestsByPriority;

                    // Separate the unavoidable immediate first-viewport
                    // race from a normal browsing pause. Jump to a new
                    // unvisited region (not the earlier top-row round-trip),
                    // let its first viewport become ready, then allow only
                    // a small, fixed 200ms dwell for scheduled lookahead.
                    // Measure the same real mounted offset path afterward.
                    // Do not replace the immediate cold-scroll probe above.
                    viewer.ScrollToAsset(Math.Min(count - 1, count / 2 + 137));
                    Dispatcher.UIThread.RunJobs();
                    await WaitForViewportReadyAsync(viewer);
                    beforeSettledDwell = viewer.LookaheadDiagnostics;
                    await Task.Delay(settledDwell);
                    Dispatcher.UIThread.RunJobs();
                    afterSettledDwell = viewer.LookaheadDiagnostics;
                    var dwellState = session.Diagnostics;
                    settledLastVisibleAssetIndex =
                        viewer.LastVisibleAssetIndex ?? -1;
                    settledForwardWheel = await MeasureSmallScrollAsync(
                        viewer,
                        reverse: settledDirection == "reverse",
                        traceSteps: traceSettled,
                        captureFirstOffset: captureFrameOutput is null
                            ? null
                            : () =>
                            {
                                // This is a Skia-rendered frame, not merely
                                // Image.Source/UI-ready state. Keep capture
                                // opt-in: rendering may advance the timing
                                // being measured, so this separate diagnostic
                                // run must NEVER replace acceptance baselines.
                                var png = Path.GetFullPath(
                                    captureFrameOutput);
                                Directory.CreateDirectory(
                                    Path.GetDirectoryName(png)!);
                                using var frame =
                                    window.CaptureRenderedFrame()
                                    ?? throw new InvalidOperationException(
                                        "Skia headless renderer returned no frame.");
                                frame.Save(png, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
                                if (new FileInfo(png).Length <= 64)
                                {
                                    throw new InvalidOperationException(
                                        "Captured rendered-frame PNG was empty.");
                                }

                                // Do NOT infer actual painted pixels from
                                // Image.Source/IsReady: directly examine
                                // the saved Skia raster for this known
                                // synthetic-color fixture.
                                renderedFrameAudit =
                                    RenderedFrameTileAudit.Inspect(
                                        png, viewer.Columns);
                                Console.WriteLine(
                                    "Skia first-offset bottom row: "
                                    + $"blue={renderedFrameAudit.Value.BlueThumbnailSamples}, "
                                    + $"dark={renderedFrameAudit.Value.DarkPlaceholderSamples}, "
                                    + $"other={renderedFrameAudit.Value.OtherSamples} "
                                    + $"of {renderedFrameAudit.Value.SampledColumns} columns, "
                                    + $"sampleY={renderedFrameAudit.Value.SampleY}.");
                            });
                    afterSettledScroll = viewer.LookaheadDiagnostics;
                    if (traceSettled)
                    {
                        Console.WriteLine(FormattableString.Invariant(
                            $"[settled-direction] budget={(productBudget ? "product" : "constrained")} attached={dwellState.AttachedTiles} entries={dwellState.DecodedBitmapEntries} bytes={dwellState.DecodedBitmapBytes} intended={settledDirection} dwell_ms={settledDwell} scheduled_direction={afterSettledDwell.LastScheduledDirection} warm={settledForwardWheel.WarmBitmapHits} attempts={settledForwardWheel.WarmLookupAttempts} missing={settledForwardWheel.MissingOnFirstFrame} decoded_dwell={afterSettledDwell.BitmapsPredecoded - beforeSettledDwell.BitmapsPredecoded} no_descriptor={settledForwardWheel.WarmMissingDescriptors} unavailable={settledForwardWheel.WarmBitmapUnavailable}"));
                    }
                    Observe(viewer);
                    requestsAfterSettledSmallScroll =
                        viewer.Diagnostics.ThumbnailRequests;
                    priorityAfterSettledSmallScroll =
                        session.SourceRequestsByPriority;

                    if (wheelEvidenceDir is not null)
                    {
                        // Unlike the pre-existing 198px Offset probe,
                        // this explicitly invokes Avalonia.Headless's
                        // real routed wheel-input path. A fresh seek
                        // and 200ms rest give it its own viewport.
                        viewer.ScrollToAsset(
                            Math.Min(count - 1, count / 2 + 137));
                        Dispatcher.UIThread.RunJobs();
                        await WaitForViewportReadyAsync(viewer);
                        await Task.Delay(200);
                        Dispatcher.UIThread.RunJobs();

                        var wheelScroller = viewer.GetVisualDescendants()
                            .OfType<ScrollViewer>()
                            .FirstOrDefault()
                            ?? throw new InvalidOperationException(
                                "Wheel probe could not locate ScrollViewer.");
                        var wheelPoint = wheelScroller.TranslatePoint(
                            new Point(
                                wheelScroller.Bounds.Width / 2,
                                wheelScroller.Bounds.Height / 2),
                            window)
                            ?? throw new InvalidOperationException(
                                "Wheel probe could not locate a window-relative input point.");
                        requestsBeforeRoutedWheel =
                            viewer.Diagnostics.ThumbnailRequests;
                        priorityBeforeRoutedWheel =
                            session.SourceRequestsByPriority;
                        cancelledBeforeRoutedWheel =
                            viewer.Diagnostics.ThumbnailRequestsCancelled;
                        var beforeWheelEvents = viewer.RoutedWheelEventCount;
                        var beforeWheelOffset = wheelScroller.Offset.Y;
                        priorWheelScrollIntent =
                            viewer.CurrentScrollIntentDirection;
                        var evidenceRoot = Path.GetFullPath(
                            wheelEvidenceDir);
                        Directory.CreateDirectory(evidenceRoot);

                        // One real wheel tick: observe how far Avalonia
                        // actually scrolls, rather than assuming 198px.
                        window.MouseWheel(
                            wheelPoint, new Vector(0, -1));
                        Dispatcher.UIThread.RunJobs();
                        firstWheelOffsetDelta =
                            wheelScroller.Offset.Y - beforeWheelOffset;
                        firstWheelScrollIntent =
                            viewer.CurrentScrollIntentDirection;
                        firstWheelAudit = CaptureWheelFrame(
                            window,
                            viewer.Columns,
                            Path.Combine(
                                evidenceRoot, "first-wheel.png"));

                        // Three additional wheel ticks approximate the
                        // original one-row-offset probe, but the actual
                        // rendered and input offsets are reported as-is.
                        for (var wheel = 0; wheel < 3; wheel++)
                        {
                            window.MouseWheel(
                                wheelPoint, new Vector(0, -1));
                            Dispatcher.UIThread.RunJobs();
                        }

                        fourthWheelOffsetDelta =
                            wheelScroller.Offset.Y - beforeWheelOffset;
                        fourthWheelScrollIntent =
                            viewer.CurrentScrollIntentDirection;
                        routedWheelEventCount =
                            viewer.RoutedWheelEventCount - beforeWheelEvents;
                        fourthWheelAudit = CaptureWheelFrame(
                            window,
                            viewer.Columns,
                            Path.Combine(
                                evidenceRoot, "fourth-wheel.png"));
                        requestsAfterRoutedWheel =
                            viewer.Diagnostics.ThumbnailRequests;
                        priorityAfterRoutedWheel =
                            session.SourceRequestsByPriority;
                        cancelledAfterRoutedWheel =
                            viewer.Diagnostics.ThumbnailRequestsCancelled;

                        if (routedWheelEventCount < 4
                            || firstWheelOffsetDelta <= 0
                            || fourthWheelOffsetDelta <= firstWheelOffsetDelta
                            || firstWheelScrollIntent != 1
                            || fourthWheelScrollIntent != 1)
                        {
                            throw new InvalidOperationException(
                                "Headless wheel probe did not traverse the routed wheel input path: "
                                + $"events={routedWheelEventCount}, "
                                + $"firstDelta={firstWheelOffsetDelta:F1}, "
                                + $"fourthDelta={fourthWheelOffsetDelta:F1}, "
                                + $"intent prior/first/fourth={priorWheelScrollIntent}/{firstWheelScrollIntent}/{fourthWheelScrollIntent}.");
                        }

                        Console.WriteLine(
                            "Actual routed wheel input: "
                            + $"events={routedWheelEventCount}, "
                            + $"offset first/fourth={firstWheelOffsetDelta:F1}/{fourthWheelOffsetDelta:F1}px, "
                            + $"intent prior/first/fourth={priorWheelScrollIntent}/{firstWheelScrollIntent}/{fourthWheelScrollIntent}, "
                            + $"first blue/dark={firstWheelAudit.Value.BlueThumbnailSamples}/{firstWheelAudit.Value.DarkPlaceholderSamples}, "
                            + $"fourth blue/dark={fourthWheelAudit.Value.BlueThumbnailSamples}/{fourthWheelAudit.Value.DarkPlaceholderSamples}.");
                    }

                    if (rawWheelEvidenceDir is not null)
                    {
                        // Different page from the ordinary headless
                        // wheel test; reuse no pre-visited warm entries.
                        viewer.ScrollToAsset(
                            Math.Min(count - 1, count / 2 + 2107));
                        Dispatcher.UIThread.RunJobs();
                        await WaitForViewportReadyAsync(viewer);
                        await Task.Delay(200);
                        Dispatcher.UIThread.RunJobs();

                        rawWheelEvidence = UnflushedRoutedWheelFirstFrameProbe.Capture(
                            window,
                            viewer,
                            rasterWitness ?? throw new InvalidOperationException(
                                "Raw wheel witness was not installed."),
                            Path.GetFullPath(rawWheelEvidenceDir));
                        Console.WriteLine(
                            "Unflushed routed wheel (1 unit): "
                            + $"input events={rawWheelEvidence.Value.RoutedEvents}, "
                            + $"offset={rawWheelEvidence.Value.OffsetDeltaPixels:F1}px, "
                            + $"immediate unready={rawWheelEvidence.Value.UnreadyImmediatelyAfterInput}, "
                            + $"single-tick raster changed={rawWheelEvidence.Value.FirstTickContainsUpdatedRaster}, "
                            + $"first-tick blue/dark={rawWheelEvidence.Value.FirstTick.BlueThumbnailSamples}/{rawWheelEvidence.Value.FirstTick.DarkPlaceholderSamples}, "
                            + $"bounded dispatch passes={rawWheelEvidence.Value.PostDispatchPasses}, "
                            + $"post-dispatch witness={rawWheelEvidence.Value.PostDispatchWitnessChanged}, "
                            + $"changed gallery samples={rawWheelEvidence.Value.PostDispatchChangedViewerSamples}, "
                            + $"post-dispatch blue/dark={rawWheelEvidence.Value.PostDispatch.BlueThumbnailSamples}/{rawWheelEvidence.Value.PostDispatch.DarkPlaceholderSamples}, "
                            + $"post-flush blue/dark={rawWheelEvidence.Value.Settled.BlueThumbnailSamples}/{rawWheelEvidence.Value.Settled.DarkPlaceholderSamples}.");
                    }

                    viewer.SelectAsset(count - 1);
                    Observe(viewer);

                    finalColumns = viewer.Columns;

                    window.Close();
                    await WaitForViewerIdleAsync(session);
                    finalDiagnostics = viewer.Diagnostics;
                    priorityFinal = session.SourceRequestsByPriority;
                    finalTileReadiness = viewer.TileReadiness;
                    if (priorityFinal.Total != finalDiagnostics.ThumbnailRequests)
                    {
                        throw new InvalidOperationException(
                            "Source request priority accounting does not equal overall source work: "
                            + $"foreground={priorityFinal.Foreground}, "
                            + $"background={priorityFinal.Background}, "
                            + $"interactive={priorityFinal.Interactive}, "
                            + $"total={finalDiagnostics.ThumbnailRequests}.");
                    }

                    if (wheelEvidenceDir is not null)
                    {
                        Console.WriteLine(
                            "Routed wheel source-work stages: "
                            + $"firstViewport={requestsAfterInitialViewport}, "
                            + $"coldSmall={requestsAfterColdSmallScroll}, "
                            + $"fastSeek={requestsAfterFastSeek}, "
                            + $"settledSmall={requestsAfterSettledSmallScroll}, "
                            + $"beforeWheel={requestsBeforeRoutedWheel}, "
                            + $"afterWheel={requestsAfterRoutedWheel}, "
                            + $"final={finalDiagnostics.ThumbnailRequests}, "
                            + $"wheelCancelledDelta={cancelledAfterRoutedWheel - cancelledBeforeRoutedWheel}.");
                        Console.WriteLine(
                            "Source requests by priority: "
                            + $"first(F/B/I)={priorityAfterInitialViewport.Foreground}/{priorityAfterInitialViewport.Background}/{priorityAfterInitialViewport.Interactive}, "
                            + $"cold(F/B/I)={priorityAfterColdSmallScroll.Foreground}/{priorityAfterColdSmallScroll.Background}/{priorityAfterColdSmallScroll.Interactive}, "
                            + $"fast(F/B/I)={priorityAfterFastSeek.Foreground}/{priorityAfterFastSeek.Background}/{priorityAfterFastSeek.Interactive}, "
                            + $"settled(F/B/I)={priorityAfterSettledSmallScroll.Foreground}/{priorityAfterSettledSmallScroll.Background}/{priorityAfterSettledSmallScroll.Interactive}, "
                            + $"preWheel(F/B/I)={priorityBeforeRoutedWheel.Foreground}/{priorityBeforeRoutedWheel.Background}/{priorityBeforeRoutedWheel.Interactive}, "
                            + $"postWheel(F/B/I)={priorityAfterRoutedWheel.Foreground}/{priorityAfterRoutedWheel.Background}/{priorityAfterRoutedWheel.Interactive}, "
                            + $"final(F/B/I)={priorityFinal.Foreground}/{priorityFinal.Background}/{priorityFinal.Interactive}.");
                    }

                    if (finalDiagnostics.AttachedTiles != 0)
                    {
                        throw new InvalidOperationException(
                            $"Viewer teardown left {finalDiagnostics.AttachedTiles} tile(s) attached.");
                    }

                    if (finalDiagnostics.InFlightThumbnailRequests != 0)
                    {
                        throw new InvalidOperationException(
                            $"Viewer teardown left {finalDiagnostics.InFlightThumbnailRequests} thumbnail request(s) in-flight.");
                    }

                    return 0;

                    void Observe(ThumbnailViewerControl control)
                    {
                        var diagnostics = control.Diagnostics;

                        maxRealizedRows = Math.Max(
                            maxRealizedRows,
                            control.RealizedRowCount);
                        maxAttachedTiles = Math.Max(
                            maxAttachedTiles,
                            diagnostics.AttachedTiles);
                        maxReadyTiles = Math.Max(
                            maxReadyTiles,
                            diagnostics.ReadyTiles);
                        maxDecodedBitmapEntries = Math.Max(
                            maxDecodedBitmapEntries,
                            diagnostics.DecodedBitmapEntries);
                        maxDecodedBitmapBytes = Math.Max(
                            maxDecodedBitmapBytes,
                            diagnostics.DecodedBitmapBytes);
                        maxConcurrentBitmapDecodes = Math.Max(
                            maxConcurrentBitmapDecodes,
                            diagnostics.PeakConcurrentBitmapDecodes);
                    }
                },
                CancellationToken.None);

            await peak.DisposeAsync();
            peakWorkingSetBytes = peak.PeakWorkingSetBytes;
            peakAdditionalWorkingSetBytes = peak.PeakAdditionalWorkingSetBytes;

            if (count == 100_000)
            {
                var cursor = await MeasureLibraryCursorIntegrationAsync(
                    recorder,
                    tempRoot,
                    count);
                cursorEndSeekPages = cursor.EndSeekPages;
                cursorRandomSeekPages = cursor.RandomSeekPages;
                cursorCachedPages = cursor.CachedPages;
                cursorCheckpoints = cursor.Checkpoints;
            }

            await recorder.WriteJsonAsync(
                output,
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["kind"] = "viewer-core",
                    ["asset_count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["prefetch_rows"] = prefetchRows.ToString(CultureInfo.InvariantCulture),
                    ["columns"] = finalColumns.ToString(CultureInfo.InvariantCulture),
                    ["max_realized_rows"] = maxRealizedRows.ToString(CultureInfo.InvariantCulture),
                    ["max_attached_tiles"] = maxAttachedTiles.ToString(CultureInfo.InvariantCulture),
                    ["max_ready_tiles"] = maxReadyTiles.ToString(CultureInfo.InvariantCulture),
                    ["max_decoded_bitmap_entries"] = maxDecodedBitmapEntries.ToString(CultureInfo.InvariantCulture),
                    ["max_decoded_bitmap_bytes"] = maxDecodedBitmapBytes.ToString(CultureInfo.InvariantCulture),
                    ["skia_frame_audit_columns"] = renderedFrameAudit?.SampledColumns.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["skia_frame_blue_thumbnail_samples"] = renderedFrameAudit?.BlueThumbnailSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["skia_frame_dark_placeholder_samples"] = renderedFrameAudit?.DarkPlaceholderSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["skia_frame_other_samples"] = renderedFrameAudit?.OtherSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["skia_frame_sample_y"] = renderedFrameAudit?.SampleY.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["small_scroll_input_kind"] = "direct-scrollviewer-offset",
                    ["wheel_probe_input_kind"] = wheelEvidenceDir is null ? "not-captured" : "routed-headless-mouse-wheel",
                    ["wheel_probe_routed_event_count"] = routedWheelEventCount.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_checkpoint_first_viewport"] = requestsAfterInitialViewport.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_checkpoint_cold_small"] = requestsAfterColdSmallScroll.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_checkpoint_fast_seek"] = requestsAfterFastSeek.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_checkpoint_settled_small"] = requestsAfterSettledSmallScroll.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_checkpoint_before_input"] = requestsBeforeRoutedWheel.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_checkpoint_after_input"] = requestsAfterRoutedWheel.ToString(CultureInfo.InvariantCulture),
                    ["wheel_request_cancellations_during_input"] = (cancelledAfterRoutedWheel - cancelledBeforeRoutedWheel).ToString(CultureInfo.InvariantCulture),
                    ["wheel_probe_first_offset_px"] = firstWheelOffsetDelta.ToString("F3", CultureInfo.InvariantCulture),
                    ["wheel_probe_fourth_offset_px"] = fourthWheelOffsetDelta.ToString("F3", CultureInfo.InvariantCulture),
                    ["wheel_probe_scroll_intent_before"] = priorWheelScrollIntent.ToString(CultureInfo.InvariantCulture),
                    ["wheel_probe_scroll_intent_after_first"] = firstWheelScrollIntent.ToString(CultureInfo.InvariantCulture),
                    ["wheel_probe_scroll_intent_after_fourth"] = fourthWheelScrollIntent.ToString(CultureInfo.InvariantCulture),
                    ["wheel_probe_first_blue"] = firstWheelAudit?.BlueThumbnailSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_probe_first_dark"] = firstWheelAudit?.DarkPlaceholderSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_probe_fourth_blue"] = fourthWheelAudit?.BlueThumbnailSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_probe_fourth_dark"] = fourthWheelAudit?.DarkPlaceholderSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_input_kind"] = wheelSequenceEvidence is null ? "not-captured" : "routed-pointerwheel-first-raster",
                    ["wheel_sequence_layout"] = wheelSequenceEvidence is null ? "not-captured" : sequenceLayout.ToString().ToLowerInvariant(),
                    ["wheel_sequence_density"] = wheelSequenceEvidence is null ? "not-captured" : sequenceDensity.ToString(CultureInfo.InvariantCulture),
                    ["wheel_sequence_columns"] = wheelSequenceEvidence is null ? "not-captured" : finalColumns.ToString(CultureInfo.InvariantCulture),
                    ["wheel_sequence_steps"] = wheelSequenceEvidence?.Steps.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_forward_steps"] = wheelSequenceEvidence?.ForwardSteps.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_reverse_steps"] = wheelSequenceEvidence?.ReverseSteps.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_direction_changes"] = wheelSequenceEvidence?.DirectionChanges.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_immediate_unready_max"] = wheelSequenceEvidence?.MaxImmediateUnready.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_rendered_unready_max"] = wheelSequenceEvidence?.MaxRenderedUnready.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_changed_samples_min"] = wheelSequenceEvidence?.MinChangedSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_dispatch_passes_max"] = wheelSequenceEvidence?.MaxPasses.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["wheel_sequence_source_requests_added"] = wheelSequenceEvidence?.NewSourceRequests.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_probe_input_kind"] = rawWheelEvidence is null ? "not-captured" : "routed-pointerwheel-no-auto-flush",
                    ["raw_wheel_routed_event_count"] = rawWheelEvidence?.RoutedEvents.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_offset_delta_px"] = rawWheelEvidence?.OffsetDeltaPixels.ToString("F3", CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_direction_before"] = rawWheelEvidence?.DirectionBefore.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_direction_after"] = rawWheelEvidence?.DirectionAfter.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_immediate_unready"] = rawWheelEvidence?.UnreadyImmediatelyAfterInput.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_first_tick_raster_changed"] = rawWheelEvidence?.FirstTickContainsUpdatedRaster.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_first_tick_blue"] = rawWheelEvidence?.FirstTick.BlueThumbnailSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_first_tick_sample_y"] = rawWheelEvidence?.FirstTick.SampleY.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_first_tick_dark"] = rawWheelEvidence?.FirstTick.DarkPlaceholderSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_pre_witness_valid"] = rawWheelEvidence?.PreInputWitnessValid.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_first_tick_witness_changed"] = rawWheelEvidence?.FirstTickWitnessChanged.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_passes"] = rawWheelEvidence?.PostDispatchPasses.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_witness_changed"] = rawWheelEvidence?.PostDispatchWitnessChanged.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_frame_changed"] = rawWheelEvidence?.PostDispatchRasterChanged.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_changed_viewer_samples"] = rawWheelEvidence?.PostDispatchChangedViewerSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_blue"] = rawWheelEvidence?.PostDispatch.BlueThumbnailSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_sample_y"] = rawWheelEvidence?.PostDispatch.SampleY.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_dispatch_dark"] = rawWheelEvidence?.PostDispatch.DarkPlaceholderSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_flush_blue"] = rawWheelEvidence?.Settled.BlueThumbnailSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_flush_sample_y"] = rawWheelEvidence?.Settled.SampleY.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["raw_wheel_post_flush_dark"] = rawWheelEvidence?.Settled.DarkPlaceholderSamples.ToString(CultureInfo.InvariantCulture) ?? "not-captured",
                    ["max_concurrent_bitmap_decodes"] = maxConcurrentBitmapDecodes.ToString(CultureInfo.InvariantCulture),
                    ["thumbnail_requests"] = finalDiagnostics.ThumbnailRequests.ToString(CultureInfo.InvariantCulture),
                    ["source_requests_foreground"] = priorityFinal.Foreground.ToString(CultureInfo.InvariantCulture),
                    ["source_requests_background"] = priorityFinal.Background.ToString(CultureInfo.InvariantCulture),
                    ["source_requests_interactive"] = priorityFinal.Interactive.ToString(CultureInfo.InvariantCulture),
                    ["wheel_source_foreground_after_fast_seek"] = priorityAfterFastSeek.Foreground.ToString(CultureInfo.InvariantCulture),
                    ["wheel_source_background_after_fast_seek"] = priorityAfterFastSeek.Background.ToString(CultureInfo.InvariantCulture),
                    ["wheel_source_foreground_before_input"] = priorityBeforeRoutedWheel.Foreground.ToString(CultureInfo.InvariantCulture),
                    ["wheel_source_background_before_input"] = priorityBeforeRoutedWheel.Background.ToString(CultureInfo.InvariantCulture),
                    ["wheel_source_foreground_after_input"] = priorityAfterRoutedWheel.Foreground.ToString(CultureInfo.InvariantCulture),
                    ["wheel_source_background_after_input"] = priorityAfterRoutedWheel.Background.ToString(CultureInfo.InvariantCulture),
                    ["thumbnail_requests_coalesced"] = finalDiagnostics.ThumbnailRequestsCoalesced.ToString(CultureInfo.InvariantCulture),
                    ["thumbnail_requests_cancelled"] = finalDiagnostics.ThumbnailRequestsCancelled.ToString(CultureInfo.InvariantCulture),
                    ["thumbnail_requests_failed"] = finalDiagnostics.ThumbnailRequestsFailed.ToString(CultureInfo.InvariantCulture),
                    ["tile_load_failures"] = finalDiagnostics.TileLoadFailures.ToString(CultureInfo.InvariantCulture),
                    // UI bitmap assignment, not a compositor-present fence:
                    // keep these distinct from source thumbnail requests.
                    ["tile_load_started"] = finalTileReadiness.Started.ToString(CultureInfo.InvariantCulture),
                    ["tile_ui_ready"] = finalTileReadiness.Ready.ToString(CultureInfo.InvariantCulture),
                    ["tile_ui_ready_bitmap_cache_hits"] = finalTileReadiness.ReadyFromBitmapCache.ToString(CultureInfo.InvariantCulture),
                    ["tile_detached_before_ready"] = finalTileReadiness.CancelledBeforeReady.ToString(CultureInfo.InvariantCulture),
                    ["tile_attach_to_ui_ready_mean_ms"] = finalTileReadiness.MeanAttachToReadyMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["tile_attach_to_ui_ready_max_ms"] = finalTileReadiness.MaxAttachToReadyMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["tile_metadata_mean_ms"] = finalTileReadiness.MeanMetadataMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["tile_thumbnail_source_mean_ms"] = finalTileReadiness.MeanThumbnailSourceMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["tile_bitmap_acquire_mean_ms"] = finalTileReadiness.MeanBitmapAcquireMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["small_scroll_forward_steps"] = forwardWheel.Steps.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_forward_missing_on_first_frame"] = forwardWheel.MissingOnFirstFrame.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_forward_max_ui_ready_wait_ms"] = forwardWheel.MaxWaitMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["small_scroll_forward_warm_bitmap_hits"] = forwardWheel.WarmBitmapHits.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_forward_warm_lookup_attempts"] = forwardWheel.WarmLookupAttempts.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_forward_no_descriptor"] = forwardWheel.WarmMissingDescriptors.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_forward_bitmap_unavailable"] = forwardWheel.WarmBitmapUnavailable.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_steps"] = reverseWheel.Steps.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_missing_on_first_frame"] = reverseWheel.MissingOnFirstFrame.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_max_ui_ready_wait_ms"] = reverseWheel.MaxWaitMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_warm_bitmap_hits"] = reverseWheel.WarmBitmapHits.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_warm_lookup_attempts"] = reverseWheel.WarmLookupAttempts.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_no_descriptor"] = reverseWheel.WarmMissingDescriptors.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_reverse_bitmap_unavailable"] = reverseWheel.WarmBitmapUnavailable.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_steps"] = settledForwardWheel.Steps.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_missing_on_first_frame"] = settledForwardWheel.MissingOnFirstFrame.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_max_ui_ready_wait_ms"] = settledForwardWheel.MaxWaitMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_warm_bitmap_hits"] = settledForwardWheel.WarmBitmapHits.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_warm_lookup_attempts"] = settledForwardWheel.WarmLookupAttempts.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_no_descriptor"] = settledForwardWheel.WarmMissingDescriptors.ToString(CultureInfo.InvariantCulture),
                    ["small_scroll_settled_forward_bitmap_unavailable"] = settledForwardWheel.WarmBitmapUnavailable.ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_scheduled_before_dwell"] = beforeSettledDwell.Scheduled.ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_scheduled_during_dwell"] = (afterSettledDwell.Scheduled - beforeSettledDwell.Scheduled).ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_cancelled_during_dwell"] = (afterSettledDwell.CancelledBeforeCompletion - beforeSettledDwell.CancelledBeforeCompletion).ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_source_completed_during_dwell"] = (afterSettledDwell.SourcePrefetchCompleted - beforeSettledDwell.SourcePrefetchCompleted).ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_eligible_during_dwell"] = (afterSettledDwell.EligibleForPredecode - beforeSettledDwell.EligibleForPredecode).ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_predecoded_during_dwell"] = (afterSettledDwell.BitmapsPredecoded - beforeSettledDwell.BitmapsPredecoded).ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_predecoded_during_scroll"] = (afterSettledScroll.BitmapsPredecoded - afterSettledDwell.BitmapsPredecoded).ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_last_scheduled_row"] = afterSettledDwell.LastScheduledRow.ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_last_predecode_start"] = afterSettledDwell.LastPredecodeStartIndex.ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_last_direction"] = afterSettledDwell.LastScheduledDirection.ToString(CultureInfo.InvariantCulture),
                    ["settled_lookahead_last_visible_index"] = settledLastVisibleAssetIndex.ToString(CultureInfo.InvariantCulture),
                    ["last_tile_load_error"] = finalDiagnostics.LastTileLoadError ?? string.Empty,
                    ["inflight_thumbnail_requests"] = finalDiagnostics.InFlightThumbnailRequests.ToString(CultureInfo.InvariantCulture),
                    ["final_attached_tiles"] = finalDiagnostics.AttachedTiles.ToString(CultureInfo.InvariantCulture),
                    ["final_ready_tiles"] = finalDiagnostics.ReadyTiles.ToString(CultureInfo.InvariantCulture),
                    ["decoded_bitmap_entries"] = finalDiagnostics.DecodedBitmapEntries.ToString(CultureInfo.InvariantCulture),
                    ["decoded_bitmap_bytes"] = finalDiagnostics.DecodedBitmapBytes.ToString(CultureInfo.InvariantCulture),
                    ["active_bitmap_decodes"] = finalDiagnostics.ActiveBitmapDecodes.ToString(CultureInfo.InvariantCulture),
                    ["peak_concurrent_bitmap_decodes"] = finalDiagnostics.PeakConcurrentBitmapDecodes.ToString(CultureInfo.InvariantCulture),
                    ["bitmap_decode_concurrency_limit"] = DecodedBitmapCache.DecodeConcurrencyLimit.ToString(CultureInfo.InvariantCulture),
                    ["peak_working_set_bytes"] = peakWorkingSetBytes.ToString(CultureInfo.InvariantCulture),
                    ["peak_additional_working_set_bytes"] = peakAdditionalWorkingSetBytes.ToString(CultureInfo.InvariantCulture),
                    ["cursor_end_seek_pages"] = cursorEndSeekPages.ToString(CultureInfo.InvariantCulture),
                    ["cursor_random_seek_pages"] = cursorRandomSeekPages.ToString(CultureInfo.InvariantCulture),
                    ["cursor_cached_pages"] = cursorCachedPages.ToString(CultureInfo.InvariantCulture),
                    ["cursor_checkpoints"] = cursorCheckpoints.ToString(CultureInfo.InvariantCulture)
                });

            Console.WriteLine(
                $"Viewer benchmark: assets={count:N0}, realized rows max={maxRealizedRows}, tiles max={maxAttachedTiles}");
            Console.WriteLine($"Result: {Path.GetFullPath(output)}");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static RenderedFrameTileAudit CaptureWheelFrame(
        Window window,
        int columns,
        string pngPath)
    {
        using var frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException(
                "Actual wheel input left no captured Skia frame.");
        frame.Save(pngPath, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        if (new FileInfo(pngPath).Length <= 64)
        {
            throw new InvalidOperationException(
                "Actual wheel input produced an empty Skia PNG.");
        }

        return RenderedFrameTileAudit.Inspect(pngPath, columns);
    }

    private readonly record struct ScrollProbeResult(
        int Steps,
        int MissingOnFirstFrame,
        double MaxWaitMilliseconds,
        long WarmBitmapHits,
        long WarmLookupAttempts,
        long WarmMissingDescriptors,
        long WarmBitmapUnavailable);

    private static async Task<ScrollProbeResult> MeasureSmallScrollAsync(
        ThumbnailViewerControl viewer,
        bool reverse,
        Action? captureFirstOffset = null,
        bool traceSteps = false)
    {
        var scroller = viewer.GetVisualDescendants()
            .OfType<ScrollViewer>()
            .FirstOrDefault()
            ?? throw new InvalidOperationException(
                "Small-scroll benchmark could not locate gallery ScrollViewer.");
        var maximumOffset = Math.Max(
            0,
            scroller.Extent.Height - scroller.Viewport.Height);
        // Advance by approximately one visual row, including spacing.
        // This uses the same ScrollViewer offset path as wheel, touch
        // and scrollbar motion, not random ScrollIntoView seeks.
        const double step = 198;
        const int stepCount = 3;
        if (maximumOffset < step * stepCount)
        {
            throw new InvalidOperationException(
                "Small-scroll benchmark requires more scrollable rows.");
        }

        var missing = 0;
        var maxWait = 0.0;
        var beforeWarmHits =
            viewer.TileReadiness.ReadyFromBitmapCache;
        var beforeWarmLookups = viewer.WarmPresentationDiagnostics;

        for (var i = 0; i < stepCount; i++)
        {
            var stepWarm = traceSteps ? viewer.TileReadiness.ReadyFromBitmapCache : 0;
            var stepLookups = traceSteps ? viewer.WarmPresentationDiagnostics : default;
            var nextOffset = Math.Clamp(
                scroller.Offset.Y + (reverse ? -step : step),
                0,
                maximumOffset);
            scroller.Offset = new Vector(
                scroller.Offset.X,
                nextOffset);
            Dispatcher.UIThread.RunJobs();
            if (i == 0)
            {
                captureFirstOffset?.Invoke();
            }

            // Sample immediately after layout/row realization to find
            // whether the next viewport momentarily has empty tiles.
            var stepMissing = CountUnreadyVisibleTiles(viewer);
            missing += stepMissing;
            if (traceSteps)
            {
                var stepAfter = viewer.WarmPresentationDiagnostics;
                Console.WriteLine(FormattableString.Invariant(
                    $"[settled-step] step={i + 1} missing={stepMissing} warm={viewer.TileReadiness.ReadyFromBitmapCache - stepWarm} attempts={stepAfter.LookupAttempts - stepLookups.LookupAttempts} no_descriptor={stepAfter.MissingDescriptor - stepLookups.MissingDescriptor} unavailable={stepAfter.BitmapUnavailable - stepLookups.BitmapUnavailable}"));
            }
            var wait = Stopwatch.StartNew();
            for (var attempt = 0;
                 attempt < 1500
                 && CountUnreadyVisibleTiles(viewer) != 0;
                 attempt++)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(1);
            }

            wait.Stop();
            if (CountUnreadyVisibleTiles(viewer) != 0)
            {
                var viewport = viewer.ViewportReadiness;
                var diagnostic = viewer.Diagnostics;
                throw new InvalidOperationException(
                    $"Small-scroll { (reverse ? "reverse" : "forward") } step {i + 1} left unloaded visible tiles: "
                    + $"offset={scroller.Offset.Y:F1}, visible={viewport.VisibleTiles}, unready={viewport.UnreadyTiles}, "
                    + $"attached={diagnostic.AttachedTiles}, ready={diagnostic.ReadyTiles}, "
                    + $"realizedRows={viewer.RealizedRowCount}, "
                    + $"first={viewer.FirstVisibleAssetIndex}, last={viewer.LastVisibleAssetIndex}, "
                    + $"sourceInFlight={diagnostic.InFlightThumbnailRequests}, activeDecodes={diagnostic.ActiveBitmapDecodes}, "
                    + $"tileStates=[{viewer.DescribeUnreadyVisibleTilesForDiagnostics()}], "
                    + $"tileStarted={viewer.TileReadiness.Started}, tileReady={viewer.TileReadiness.Ready}, "
                    + $"tileCancelled={viewer.TileReadiness.CancelledBeforeReady}, "
                    + $"lastError={diagnostic.LastTileLoadError ?? "none"}.");
            }

            maxWait = Math.Max(
                maxWait,
                wait.Elapsed.TotalMilliseconds);
        }

        var afterWarmLookups = viewer.WarmPresentationDiagnostics;
        return new ScrollProbeResult(
            stepCount,
            missing,
            maxWait,
            viewer.TileReadiness.ReadyFromBitmapCache
                - beforeWarmHits,
            afterWarmLookups.LookupAttempts - beforeWarmLookups.LookupAttempts,
            afterWarmLookups.MissingDescriptor - beforeWarmLookups.MissingDescriptor,
            afterWarmLookups.BitmapUnavailable - beforeWarmLookups.BitmapUnavailable);
    }

    private static int CountUnreadyVisibleTiles(
        ThumbnailViewerControl viewer)
    {
        var actual = viewer.ViewportReadiness;
        // A viewport without a single realized intersecting tile is
        // not a successful empty viewport; the layout may be pending.
        return actual.VisibleTiles > 0
            ? actual.UnreadyTiles
            : 1;
    }

    private static async Task<CursorIntegrationResult> MeasureLibraryCursorIntegrationAsync(
        BenchmarkRecorder recorder,
        string tempRoot,
        long count)
    {
        var databasePath = Path.Combine(tempRoot, "viewer-cursor.db");
        var libraryRoot = Path.Combine(tempRoot, "viewer-cursor-root");
        Directory.CreateDirectory(libraryRoot);

        var database = new LibraryDatabase(databasePath);
        await database.InitializeAsync();

        var repository = new LibraryRepository(database);
        var library = await repository.RegisterLibraryAsync(
            "Viewer benchmark",
            libraryRoot);

        const int ingestBatchSize = 4096;
        await using (var ingest = await repository.OpenIngestSessionAsync(library.Id))
        {
            var batch = new List<AssetUpsert>(ingestBatchSize);
            var baseTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            for (long index = 0; index < count; index++)
            {
                batch.Add(new AssetUpsert(
                    $"fixture/{index:D8}.jpg",
                    100_000 + index,
                    baseTime.AddSeconds(index),
                    512,
                    512,
                    "jpeg"));

                if (batch.Count == ingestBatchSize)
                {
                    await ingest.WriteBatchAsync(batch);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await ingest.WriteBatchAsync(batch);
            }
        }

        LibraryDatabase.ClearPools();

        var service = new LibraryService(databasePath);
        await service.InitializeAsync();

        using var provider = new CursorPagedViewerAssetProvider(
            new LibraryBenchmarkPageSource(service, library.Id, count),
            new ViewerOptions
            {
                MetadataPageSize = 256,
                MetadataPageCacheSize = 8,
                CursorCheckpointStride = 16,
                CursorCheckpointLimit = 128
            });

        using (recorder.Measure("viewer.cursor_seek_end"))
        {
            var last = await provider.GetAssetAsync(count - 1);
            if (last.Id != 1)
            {
                throw new InvalidOperationException(
                    $"100k cursor end seek resolved asset {last.Id}, expected oldest asset id 1.");
            }
        }

        var afterEnd = provider.Diagnostics;
        var pagesAfterEnd = afterEnd.PagesFetched;

        var randomIndexes = new long[]
        {
            5_000, 95_000, 12_500, 87_500, 25_000,
            75_000, 33_333, 66_666, 1_000, 99_000,
            40_000, 60_000, 20_000, 80_000, 10_000,
            90_000, 45_000, 55_000, 30_000, 70_000,
            2_500, 97_500, 15_000, 85_000, 35_000,
            65_000, 22_500, 77_500, 42_500, 57_500,
            7_500, 92_500, 27_500, 72_500, 47_500,
            52_500, 17_500, 82_500, 37_500, 62_500
        };

        using (recorder.Measure("viewer.cursor_random_seek"))
        {
            foreach (var index in randomIndexes)
            {
                _ = await provider.GetAssetAsync(Math.Min(index, count - 1));
            }
        }

        var final = provider.Diagnostics;

        LibraryDatabase.ClearPools();

        return new CursorIntegrationResult(
            pagesAfterEnd,
            final.PagesFetched - pagesAfterEnd,
            final.CachedPages,
            final.CursorCheckpoints);
    }

    private static async Task WaitForViewportReadyAsync(ThumbnailViewerControl viewer)
    {
        for (var attempt = 0; attempt < 1500; attempt++)
        {
            Dispatcher.UIThread.RunJobs();

            var diagnostics = viewer.Diagnostics;
            if (diagnostics.AttachedTiles > 0
                && diagnostics.ReadyTiles == diagnostics.AttachedTiles
                && diagnostics.ActiveBitmapDecodes == 0)
            {
                return;
            }

            await Task.Delay(1);
        }

        var final = viewer.Diagnostics;
        throw new InvalidOperationException(
            $"Viewer viewport did not become image-ready: attached={final.AttachedTiles}, ready={final.ReadyTiles}, decodes={final.ActiveBitmapDecodes}, inflight={final.InFlightThumbnailRequests}.");
    }

    private static async Task WaitForViewerIdleAsync(ViewerSession session)
    {
        for (var attempt = 0; attempt < 1000; attempt++)
        {
            Dispatcher.UIThread.RunJobs();

            var diagnostics = session.Diagnostics;
            if (diagnostics.AttachedTiles == 0
                && diagnostics.ReadyTiles == 0
                && diagnostics.InFlightThumbnailRequests == 0
                && diagnostics.ActiveBitmapDecodes == 0)
            {
                return;
            }

            await Task.Delay(1);
        }

        var final = session.Diagnostics;
        throw new InvalidOperationException(
            $"Viewer did not become idle after teardown: attached={final.AttachedTiles}, ready={final.ReadyTiles}, inflight={final.InFlightThumbnailRequests}, decodes={final.ActiveBitmapDecodes}.");
    }

    private static async Task WaitForRealizationAsync(ThumbnailViewerControl viewer)
    {
        for (var attempt = 0; attempt < 250; attempt++)
        {
            Dispatcher.UIThread.RunJobs();

            if (viewer.RealizedRowCount > 0
                && viewer.Diagnostics.AttachedTiles > 0
                && viewer.Diagnostics.ReadyTiles > 0)
            {
                return;
            }

            await Task.Delay(1);
        }

        throw new InvalidOperationException(
            "Viewer did not render its first decoded thumbnail within the benchmark window.");
    }

    private static void VerifyThumbnailFixture(string path)
    {
        using (var vips = NetVips.Image.NewFromFile(path))
        {
            if (vips.Width != 512 || vips.Height != 512)
            {
                throw new InvalidOperationException(
                    $"libvips fixture dimensions were {vips.Width}x{vips.Height}, expected 512x512.");
            }

            vips.Invalidate();
        }

        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 64 * 1024,
            FileOptions.SequentialScan);
        using var avalonia = new Bitmap(stream);

        if (avalonia.PixelSize.Width != 512 || avalonia.PixelSize.Height != 512)
        {
            throw new InvalidOperationException(
                $"Avalonia fixture dimensions were {avalonia.PixelSize.Width}x{avalonia.PixelSize.Height}, expected 512x512.");
        }
    }

    private static string[] CreateThumbnailFixtures(string tempRoot, int count)
    {
        VipsRuntimePolicy.EnsureConfigured();

        var seedPath = Path.Combine(tempRoot, "thumb-seed.webp");
        using (var blank = NetVips.Image.Black(512, 512, bands: 3))
        using (var values = blank.NewFromImage([48, 112, 196]))
        using (var srgb = values.Copy(interpretation: Enums.Interpretation.Srgb))
        {
            srgb.Webpsave(
                seedPath,
                q: 82,
                smartSubsample: true,
                keep: Enums.ForeignKeep.None);
        }

        var result = new string[count];
        for (var index = 0; index < count; index++)
        {
            var path = Path.Combine(tempRoot, $"thumb-{index:D3}.webp");
            File.Copy(seedPath, path);
            result[index] = path;
        }

        File.Delete(seedPath);
        return result;
    }

    private static string? ReadOption(string[] args, string name)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], name, StringComparison.Ordinal))
            {
                return args[index + 1];
            }
        }

        return null;
    }
}

internal readonly record struct CursorIntegrationResult(
    long EndSeekPages,
    long RandomSeekPages,
    int CachedPages,
    int Checkpoints);

internal sealed class LibraryBenchmarkPageSource(
    LibraryService library,
    long libraryId,
    long count) : IViewerPageSource
{
    public long Count { get; } = count;

    public async ValueTask<ViewerAssetPage> GetPageAsync(
        int limit,
        ViewerPageCursor? cursor = null,
        CancellationToken cancellationToken = default)
    {
        AssetCursor? libraryCursor = cursor is { } value
            ? new AssetCursor(value.ModifiedAtUtcTicks, value.AssetId)
            : null;

        var page = await library.GetAssetPageAsync(
            libraryId,
            limit,
            libraryCursor,
            cancellationToken).ConfigureAwait(false);

        var items = page.Items
            .Select(static asset => new ViewerAsset(
                asset.Id,
                asset.SourceRevision,
                asset.RelativePath,
                asset.FileName,
                asset.FileSize,
                asset.ModifiedAtUtc.UtcDateTime.Ticks))
            .ToArray();

        ViewerPageCursor? next = page.NextCursor is { } nextCursor
            ? new ViewerPageCursor(
                nextCursor.ModifiedAtUtcTicks,
                nextCursor.Id)
            : null;

        return new ViewerAssetPage(items, next);
    }
}

internal sealed class BenchmarkApplication : Application
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<BenchmarkApplication>()
            .UseHarfBuzz()
            .UseSkia()
            .UseHeadless(
                new AvaloniaHeadlessPlatformOptions
                {
                    UseHeadlessDrawing = false,
                    OverlayPopups = false
                });

    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
    }
}

internal sealed class FixtureAssetProvider(long count) : IViewerAssetProvider
{
    public long Count { get; } = count;

    public ValueTask<ViewerAsset> GetAssetAsync(
        long index,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if ((ulong)index >= (ulong)Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return ValueTask.FromResult(
            new ViewerAsset(
                index + 1,
                1,
                $"fixture/{index:D8}.jpg",
                $"asset-{index:D8}.jpg",
                100_000 + index,
                DateTimeOffset.UnixEpoch.AddSeconds(index).UtcDateTime.Ticks));
    }
}

internal sealed class DelayedBenchmarkThumbnailProvider(
    IReadOnlyList<string> paths,
    TimeSpan delay) : IViewerThumbnailProvider
{
    public async ValueTask<ViewerThumbnail> RequestAsync(
        ViewerAsset asset,
        ViewerThumbnailPriority priority,
        CancellationToken cancellationToken = default)
    {
        await Task.Delay(delay, cancellationToken);

        var path = paths[checked((int)(asset.Id % paths.Count))];
        return new ViewerThumbnail(
            $"fixture-{asset.Id}",
            path,
            512,
            512);
    }
}
