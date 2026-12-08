using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls.ApplicationLifetimes;
using Lumine.Diagnostics;
using Lumine.Image;

namespace Lumine.App;

internal sealed record RealLibraryAcceptanceOptions(
    string LibraryRoot,
    AppDataPaths DataPaths,
    string OutputPath,
    string Mode,
    int MinimumAssets,
    TimeSpan BrowseDuration,
    TimeSpan IdleDuration)
{
    public static RealLibraryAcceptanceOptions Parse(
        IReadOnlyList<string> args)
    {
        var libraryRoot =
            GetRequiredValue(
                args,
                "--library-dir=");
        var dataRoot =
            GetRequiredValue(
                args,
                "--data-dir=");
        var output =
            GetRequiredValue(
                args,
                "--output=");

        var mode =
            GetOptionalValue(
                args,
                "--mode=")
            ?? "unspecified";

        var minimumAssets =
            ParseInt(
                GetOptionalValue(
                    args,
                    "--min-assets="),
                defaultValue: 1000,
                minimum: 1,
                maximum: 10_000_000,
                "min-assets");

        var browseSeconds =
            ParseInt(
                GetOptionalValue(
                    args,
                    "--browse-seconds="),
                defaultValue: 60,
                minimum: 1,
                maximum: 3600,
                "browse-seconds");

        var idleSeconds =
            ParseInt(
                GetOptionalValue(
                    args,
                    "--idle-seconds="),
                defaultValue: 10,
                minimum: 1,
                maximum: 600,
                "idle-seconds");

        return new RealLibraryAcceptanceOptions(
            Path.GetFullPath(libraryRoot),
            AppDataPaths.FromRoot(dataRoot),
            Path.GetFullPath(output),
            mode,
            minimumAssets,
            TimeSpan.FromSeconds(browseSeconds),
            TimeSpan.FromSeconds(idleSeconds));
    }

    private static string GetRequiredValue(
        IReadOnlyList<string> args,
        string prefix)
    {
        var value =
            GetOptionalValue(args, prefix);

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException(
                $"Core acceptance requires {prefix}<value>.");
        }

        return value;
    }

    private static string? GetOptionalValue(
        IReadOnlyList<string> args,
        string prefix)
    {
        var argument =
            args.FirstOrDefault(
                arg => arg.StartsWith(
                    prefix,
                    StringComparison.Ordinal));

        return argument is null
            ? null
            : argument[prefix.Length..];
    }

    private static int ParseInt(
        string? value,
        int defaultValue,
        int minimum,
        int maximum,
        string name)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return defaultValue;
        }

        if (!int.TryParse(
                value,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed)
            || parsed < minimum
            || parsed > maximum)
        {
            throw new ArgumentOutOfRangeException(
                name,
                $"Acceptance {name} must be between {minimum} and {maximum}.");
        }

        return parsed;
    }
}

internal sealed class RealLibraryAcceptanceSession
{
    public const string Switch =
        "--core-acceptance";

    private readonly BenchmarkRecorder _recorder =
        new();
    private readonly MeasurementStart _startup =
        BenchmarkRecorder.CaptureStart();
    private readonly PeakWorkingSetMonitor _peak =
        PeakWorkingSetMonitor.Start(
            TimeSpan.FromMilliseconds(25));
    private readonly Dictionary<string, string> _metadata =
        new(StringComparer.Ordinal);
    private int _windowReadyRecorded;
    private int _runStarted;

    private RealLibraryAcceptanceSession(
        RealLibraryAcceptanceOptions options)
    {
        Options = options;
    }

    public RealLibraryAcceptanceOptions Options { get; }

    public AppDataPaths DataPaths =>
        Options.DataPaths;

    public static bool IsRequested(
        IReadOnlyList<string> args) =>
        args.Any(
            static arg => string.Equals(
                arg,
                Switch,
                StringComparison.Ordinal));

    public static RealLibraryAcceptanceSession? TryCreate(
        IReadOnlyList<string> args) =>
        IsRequested(args)
            ? new RealLibraryAcceptanceSession(
                RealLibraryAcceptanceOptions.Parse(args))
            : null;

    public void MarkWindowReady()
    {
        if (Interlocked.Exchange(
                ref _windowReadyRecorded,
                1) != 0)
        {
            return;
        }

        _recorder.Complete(
            CoreMetricNames.StartupWindowReady,
            _startup);
    }

    public void Start(
        MainWindow window,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(desktop);

        if (Interlocked.Exchange(
                ref _runStarted,
                1) != 0)
        {
            return;
        }

        _ = RunAndShutdownObservedAsync(
            window,
            desktop);
    }

    private async Task RunAndShutdownObservedAsync(
        MainWindow window,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            await RunAndShutdownAsync(
                window,
                desktop);
        }
        catch (Exception exception)
        {
            Program.Host?.Log.Write(
                "acceptance",
                $"Unhandled acceptance failure: {exception}");

            Console.Error.WriteLine(
                $"Unhandled real-library acceptance failure: {exception}");

            try
            {
                if (window.IsVisible)
                {
                    window.Close();
                }
            }
            catch
            {
            }

            desktop.Shutdown(2);
        }
    }

    private async Task RunAndShutdownAsync(
        MainWindow window,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var exitCode = 0;
        Exception? failure = null;

        _metadata["acceptance.schema"] = "1";
        _metadata["acceptance.mode"] =
            Options.Mode;
        _metadata["acceptance.minimum_assets"] =
            Options.MinimumAssets.ToString(
                CultureInfo.InvariantCulture);
        _metadata["acceptance.browse_seconds"] =
            Options.BrowseDuration.TotalSeconds.ToString(
                CultureInfo.InvariantCulture);
        _metadata["acceptance.idle_seconds"] =
            Options.IdleDuration.TotalSeconds.ToString(
                CultureInfo.InvariantCulture);
        _metadata["library.path_sha256"] =
            HashPath(Options.LibraryRoot);
        _metadata["gpu.memory"] =
            "not-collected-core-has-no-owned-ai-gpu-runtime";

        foreach (var pair in
                 Program.ResourcePolicy
                     .ToDiagnosticMetadata())
        {
            _metadata[pair.Key] =
                pair.Value;
        }

        try
        {
            await RunCoreAsync(window);
        }
        catch (Exception exception)
        {
            exitCode = 2;
            failure = exception;
            RecordFailure(exception);
        }

        var shutdownStart =
            BenchmarkRecorder.CaptureStart();

        try
        {
            window.Close();

            await WaitUntilAsync(
                () => !window.IsVisible,
                TimeSpan.FromSeconds(30),
                "MainWindow did not complete coordinated acceptance shutdown.");

            _recorder.Complete(
                "acceptance.clean_shutdown",
                shutdownStart);
            _metadata["shutdown.window_closed"] =
                "true";

            var postShutdownCache =
                new ThumbnailCache(
                    Options.DataPaths.ThumbnailCachePath,
                    Program.ResourcePolicy);
            var postShutdownStats =
                await postShutdownCache.GetStatsAsync();

            WriteCacheMetadata(
                "thumbnail.cache_post_shutdown",
                postShutdownStats);
            _metadata[
                "thumbnail.cache_post_shutdown.configured_bytes"] =
                postShutdownCache.ConfiguredByteLimit.ToString(
                    CultureInfo.InvariantCulture);

            if (postShutdownStats.TotalBytes
                > postShutdownCache.ConfiguredByteLimit)
            {
                throw new InvalidOperationException(
                    $"Post-shutdown thumbnail cache exceeds its configured disk budget: {postShutdownStats.TotalBytes:N0} > {postShutdownCache.ConfiguredByteLimit:N0} bytes.");
            }

            if (postShutdownStats.InterruptedWriteCount != 0)
            {
                throw new InvalidOperationException(
                    $"Post-shutdown thumbnail cache still contains {postShutdownStats.InterruptedWriteCount:N0} interrupted write(s).");
            }
        }
        catch (Exception exception)
        {
            exitCode = 2;
            failure ??= exception;
            _metadata["shutdown.window_closed"] =
                "false";
            _metadata["shutdown.failure"] =
                NormalizeMetadataValue(
                    exception.Message);
        }

        await _peak.DisposeAsync();

        _metadata["resource.peak_working_set_bytes"] =
            _peak.PeakWorkingSetBytes.ToString(
                CultureInfo.InvariantCulture);
        _metadata["resource.peak_additional_working_set_bytes"] =
            _peak.PeakAdditionalWorkingSetBytes.ToString(
                CultureInfo.InvariantCulture);

        if (failure is null)
        {
            try
            {
                await CoreAcceptanceFunctionalScenario.RunAsync(
                    _recorder,
                    _metadata);
            }
            catch (Exception exception)
            {
                exitCode = 2;
                failure = exception;
                RecordFailure(exception);
            }
        }

        _metadata["acceptance.automated_result"] =
            failure is null
                ? "pass"
                : "fail";

        if (failure is not null)
        {
            Program.Host?.Log.Write(
                "acceptance",
                $"Real-library acceptance failed: {failure.Message}");
        }
        else
        {
            Program.Host?.Log.Write(
                "acceptance",
                "Real-library automated acceptance completed.");
        }

        try
        {
            await _recorder.WriteJsonAsync(
                Options.OutputPath,
                _metadata);
        }
        catch (Exception exception)
        {
            exitCode = 2;
            Console.Error.WriteLine(
                $"Unable to write acceptance output: {exception}");
        }

        desktop.Shutdown(exitCode);
    }

    private async Task RunCoreAsync(
        MainWindow window)
    {
        if (!Directory.Exists(
                Options.LibraryRoot))
        {
            throw new DirectoryNotFoundException(
                $"Acceptance library does not exist: {Options.LibraryRoot}");
        }

        using (_recorder.Measure(
                   "acceptance.library_open"))
        {
            await window.OpenLibraryAsync(
                Options.LibraryRoot,
                Options.DataPaths);
        }

        Program.Host?.Log.Write(
            "acceptance-stage",
            "Representative library open completed.");

        var runtime =
            window.CurrentRuntime
            ?? throw new InvalidOperationException(
                "Acceptance library did not produce a CoreViewerRuntime.");
        var shell =
            window.CurrentShell
            ?? throw new InvalidOperationException(
                "Acceptance library did not produce a CoreViewerShell.");

        if (runtime.AssetCount
            < Options.MinimumAssets)
        {
            throw new InvalidOperationException(
                $"Acceptance library has {runtime.AssetCount:N0} assets; at least {Options.MinimumAssets:N0} are required.");
        }

        _metadata["library.asset_count"] =
            runtime.AssetCount.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.bootstrap_mode"] =
            runtime.SyncSession.BootstrapMode.ToString();

        var cacheBefore =
            await runtime.ThumbnailCache.GetStatsAsync();
        WriteCacheMetadata(
            "thumbnail.cache_before",
            cacheBefore);

        var grid = shell.GridViewer;
        var detail = shell.DetailViewer;

        var viewportStart =
            BenchmarkRecorder.CaptureStart();

        await WaitForGridReadyAsync(
            grid,
            TimeSpan.FromSeconds(60));

        _recorder.Complete(
            CoreMetricNames.ViewerFirstViewportReady,
            viewportStart);
        Program.Host?.Log.Write(
            "acceptance-stage",
            "Initial viewport ready.");

        var scrollTargets =
            CreateScrollTargets(
                runtime.AssetCount);

        // Dedicated synthetic A/B diagnostic, never part of ordinary acceptance.
        var generationMode = Environment.GetEnvironmentVariable("LUMINE_GENERATION_INGESTION_ACCEPTANCE");
        if (generationMode is "baseline" or "preview" or "default" && Options.Mode == "cold")
            await MeasureGenerationForegroundAsync(runtime, grid, detail, scrollTargets, generationMode);

        foreach (var target in scrollTargets)
        {
            Program.Host?.Log.Write(
                "acceptance-stage",
                $"Fast-scroll begin target={target}.");
            await MeasureScrollAsync(
                grid,
                target);
            Program.Host?.Log.Write(
                "acceptance-stage",
                $"Fast-scroll completed target={target}.");
        }

        Program.Host?.Log.Write(
            "acceptance-stage",
            "Detail exercise begin.");
        await MeasureDetailAsync(
            detail,
            runtime.AssetCount);
        Program.Host?.Log.Write(
            "acceptance-stage",
            "Detail exercise completed.");

        Program.Host?.Log.Write(
            "acceptance-stage",
            "Long browse begin.");
        using (_recorder.Measure(
                   "acceptance.long_browse"))
        {
            await ExerciseLongBrowseAsync(
                grid,
                detail,
                scrollTargets,
                Options.BrowseDuration);
        }
        Program.Host?.Log.Write(
            "acceptance-stage",
            "Long browse completed.");

        Program.Host?.Log.Write(
            "acceptance-stage",
            "Idle settle begin.");
        using (_recorder.Measure(
                   "acceptance.idle_settle"))
        {
            await Task.Delay(
                Options.IdleDuration);
        }
        Program.Host?.Log.Write(
            "acceptance-stage",
            "Idle settle completed.");

        var viewer =
            grid.Diagnostics;
        var image =
            runtime.ThumbnailPipelineDiagnostics;
        var memoryCache =
            runtime.ThumbnailMemoryCacheStats;
        var maintenance =
            runtime.ThumbnailCacheMaintenanceDiagnostics;
        var sync =
            runtime.SyncSession.Diagnostics;
        var cacheAfter =
            await runtime.ThumbnailCache.GetStatsAsync();

        WriteViewerMetadata(viewer);
        WriteImageMetadata(image);

        // Diagnose only at the existing strict idle-settle boundary. No
        // source paths, filenames or additional I/O enter the evidence.
        var inFlight = runtime.ViewerSession.SnapshotInFlightRequests();
        var queue = runtime.ThumbnailPipelineQueueSnapshot;
        var requestDetails = string.Join(
            ";",
            inFlight.Take(16).Select(static request =>
                $"asset={request.AssetId},priority={request.Priority},waiters={request.Waiters},age_ms={request.AgeMilliseconds},completed={request.TaskCompleted},cancelled={request.CancellationRequested}"));
        _metadata["viewer.in_flight_request_detail_count"] =
            inFlight.Count.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.in_flight_request_details"] = requestDetails;
        _metadata["thumbnail.queue_interactive"] =
            queue.InteractiveQueued.ToString(CultureInfo.InvariantCulture);
        _metadata["thumbnail.queue_foreground"] =
            queue.ForegroundQueued.ToString(CultureInfo.InvariantCulture);
        _metadata["thumbnail.queue_background"] =
            queue.BackgroundQueued.ToString(CultureInfo.InvariantCulture);
        _metadata["thumbnail.active_workers"] =
            queue.ActiveWorkers.ToString(CultureInfo.InvariantCulture);
        _metadata["thumbnail.reserved_interactive_workers"] =
            runtime.ReservedInteractiveThumbnailWorkers.ToString(
                CultureInfo.InvariantCulture);
        var activeWork = runtime.SnapshotActiveThumbnailWork();
        _metadata["thumbnail.active_work_detail_count"] =
            activeWork.Count.ToString(CultureInfo.InvariantCulture);
        _metadata["thumbnail.active_work_details"] = string.Join(
            ";",
            activeWork.Take(8).Select(static work =>
                $"asset={work.AssetId},priority={work.Priority},"
                + $"phase={work.Phase},borrowed={work.BorrowedInteractiveWorker},"
                + $"cancelled={work.CancellationRequested},"
                + $"age_ms={work.AgeMilliseconds:F1},"
                + $"source_mib={work.SourceMiB:F2}"));
        WriteBackgroundTechnicalMetadata(
            ViewerTechnicalMetadataBatcher.For(
                runtime.LibraryService).Diagnostics);
        _metadata["thumbnail.storage_mode"] =
            runtime.ThumbnailStorageMode.ToString();
        _metadata["thumbnail.memory_cache_entries"] =
            memoryCache.EntryCount.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.memory_cache_bytes"] =
            memoryCache.EncodedBytes.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.memory_cache_limit_bytes"] =
            memoryCache.ByteLimit.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.memory_cache_hits"] =
            memoryCache.HitCount.ToString(
                CultureInfo.InvariantCulture);
        WriteMaintenanceMetadata(maintenance);
        WriteSyncMetadata(sync);
        WriteCacheMetadata(
            "thumbnail.cache_after",
            cacheAfter);
        _metadata["thumbnail.cache_configured_bytes"] =
            runtime.ThumbnailCache.ConfiguredByteLimit.ToString(
                CultureInfo.InvariantCulture);

        if (cacheAfter.TotalBytes
            > runtime.ThumbnailCache.ConfiguredByteLimit)
        {
            throw new InvalidOperationException(
                $"Persistent thumbnail cache exceeds its configured disk budget: {cacheAfter.TotalBytes:N0} > {runtime.ThumbnailCache.ConfiguredByteLimit:N0} bytes.");
        }

        if (memoryCache.EncodedBytes > memoryCache.ByteLimit)
        {
            throw new InvalidOperationException(
                $"Encoded thumbnail memory cache exceeds its configured budget: {memoryCache.EncodedBytes:N0} > {memoryCache.ByteLimit:N0} bytes.");
        }

        if (runtime.ThumbnailStorageMode
                == ThumbnailStorageMode.MemoryOnly
            && (cacheAfter.FileCount != 0
                || cacheAfter.TotalBytes != 0
                || cacheAfter.InterruptedWriteCount != 0))
        {
            throw new InvalidOperationException(
                $"Memory-only thumbnail mode wrote persistent cache data: files={cacheAfter.FileCount:N0}, bytes={cacheAfter.TotalBytes:N0}, interrupted={cacheAfter.InterruptedWriteCount:N0}.");
        }

        if (viewer.TileLoadFailures != 0)
        {
            throw new InvalidOperationException(
                $"Viewer reported {viewer.TileLoadFailures} visible tile load failures: {viewer.LastTileLoadError}");
        }

        if (viewer.ThumbnailRequestsFailed != 0)
        {
            throw new InvalidOperationException(
                $"Viewer reported {viewer.ThumbnailRequestsFailed} thumbnail request failure(s) after the idle-settle window.");
        }

        if (viewer.InFlightThumbnailRequests != 0)
        {
            throw new InvalidOperationException(
                $"Viewer still had {viewer.InFlightThumbnailRequests} in-flight thumbnail request(s) after the idle-settle window. requests=[{requestDetails}] queue=interactive:{queue.InteractiveQueued},foreground:{queue.ForegroundQueued},background:{queue.BackgroundQueued},active:{queue.ActiveWorkers}.");
        }

        // Cancelling speculative Viewer waiters is not sufficient if the
        // native thumbnail workers are still doing the abandoned work.
        // Keep the original 10s idle contract strict at BOTH layers.
        if (queue.ActiveWorkers != 0
            || queue.InteractiveQueued != 0
            || queue.ForegroundQueued != 0
            || queue.BackgroundQueued != 0)
        {
            throw new InvalidOperationException(
                $"Thumbnail pipeline remained busy after the idle-settle window: interactive={queue.InteractiveQueued}, foreground={queue.ForegroundQueued}, background={queue.BackgroundQueued}, active={queue.ActiveWorkers}.");
        }

        if (viewer.ActiveBitmapDecodes != 0)
        {
            throw new InvalidOperationException(
                $"Viewer still had {viewer.ActiveBitmapDecodes} active bitmap decode(s) after the idle-settle window.");
        }

        if (image.Failed != 0)
        {
            throw new InvalidOperationException(
                $"Thumbnail generation recorded {image.Failed} failure(s) during acceptance.");
        }

        if (maintenance.RunsFailed != 0)
        {
            throw new InvalidOperationException(
                $"Thumbnail cache maintenance recorded {maintenance.RunsFailed} failure(s): {maintenance.LastError}");
        }

        if (sync.ReconcileFailures != 0)
        {
            throw new InvalidOperationException(
                $"Filesystem synchronization recorded {sync.ReconcileFailures} reconciliation failure(s).");
        }

        if (sync.QueueDepth != 0)
        {
            throw new InvalidOperationException(
                $"Filesystem synchronization still had queue depth {sync.QueueDepth} after the idle-settle window.");
        }

        if (HasTrackedSourceMutation(sync))
        {
            throw new InvalidOperationException(
                $"Representative tracked library changed during acceptance; watcher observed {sync.EventsObserved} event(s), applied {sync.EventsApplied}, upserts {sync.Upserts}, deletes {sync.Deletes}, tracked renames {sync.RenameOperations}.");
        }

        if (sync.Overflows != 0)
        {
            throw new InvalidOperationException(
                $"Representative library watcher overflowed {sync.Overflows} time(s); stable-source acceptance cannot prove incremental synchronization correctness.");
        }

        if (sync.Reconciliations != 0)
        {
            throw new InvalidOperationException(
                $"Runtime filesystem synchronization performed {sync.Reconciliations} reconciliation(s); periodic/overflow full reconciliation is not accepted for the stable representative library.");
        }

        if (viewer.DecodedBitmapEntries
            > runtime.ViewerSession.Options.DecodedBitmapEntryLimit)
        {
            throw new InvalidOperationException(
                "Decoded thumbnail cache exceeded its configured entry bound.");
        }

        if (viewer.DecodedBitmapBytes
            > runtime.ViewerSession.Options.DecodedBitmapByteLimit)
        {
            throw new InvalidOperationException(
                "Decoded thumbnail cache exceeded its configured byte bound.");
        }

        Program.Host?.Log.Write(
            "acceptance-stage",
            "Product workflow acceptance begin.");

        using (_recorder.Measure(
                   "acceptance.product_workflows"))
        {
            await ProductAcceptanceFunctionalScenario.RunAsync(
                window,
                Options.DataPaths,
                _metadata);
        }

        Program.Host?.Log.Write(
            "acceptance-stage",
            "Product workflow acceptance completed.");
    }

    private async Task MeasureGenerationForegroundAsync(
        CoreViewerRuntime runtime,
        Lumine.Viewer.ThumbnailViewerControl grid,
        Lumine.Viewer.DetailViewerControl detail,
        IReadOnlyList<long> targets,
        string mode)
    {
        bool defaultMode = mode == "default";
        bool enabled = mode != "baseline";
        if (defaultMode)
        {
            // No direct start call: prove ordinary MainWindow attachment did it.
            if (runtime.SnapshotGenerationIngestion() is not { Running: true, TerminalFault: null, SliceFailures: 0 })
                throw new InvalidOperationException("Generation default attachment did not start a healthy owner.");
        }
        else if (runtime.SnapshotGenerationIngestion() is not null)
            throw new InvalidOperationException("Generation A/B must start from a clean owner.");
        if (enabled)
        {
            if (!defaultMode && !runtime.TryStartGenerationIngestion(includeSearchProjection:false))
                throw new InvalidOperationException("Generation A/B owner not acquired.");
            await WaitUntilAsync(() =>
            {
                var state = runtime.SnapshotGenerationIngestion();
                if (state is not { Running: true, TerminalFault: null, SliceFailures: 0 })
                    throw new InvalidOperationException("Generation A/B worker unhealthy.");
                return state.Value.Stored > 0;
            }, TimeSpan.FromSeconds(30), "Generation A/B did not observe background work.");
        }
        else
        {
            // Match the startup quiet interval, without a worker.
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        var before = runtime.SnapshotGenerationIngestion();
        var scrollTimes = new List<double>(targets.Count * 2);
        var detailTimes = new List<double>(4);
        var failures = grid.Diagnostics.TileLoadFailures;
        // Real displayed grid/detail controls with deterministic programmatic
        // navigation. Signal the same foreground quiet gate as routed input;
        // not a claim about physical wheel event or compositor frame latency.
        for (int pass = 0; pass < 2; pass++)
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                runtime.MarkGenerationForegroundActivity();
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                grid.ScrollToAsset(target);
                await WaitForScrollTargetAsync(grid, target, TimeSpan.FromSeconds(30));
                scrollTimes.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                if (i == 2 || i == 5)
                {
                    runtime.MarkGenerationForegroundActivity();
                    start = System.Diagnostics.Stopwatch.GetTimestamp();
                    await detail.SelectAsync(target);
                    RequireHealthyDetail(detail, "generation foreground detail");
                    detailTimes.Add(System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
                await Task.Delay(150);
            }
        }
        if (grid.Diagnostics.TileLoadFailures != failures)
            throw new InvalidOperationException("Generation A/B introduced tile failures.");

        var after = runtime.SnapshotGenerationIngestion();
        if (enabled)
        {
            if (after is not { Running: true, TerminalFault: null, SliceFailures: 0 } ||
                before is null || (!defaultMode && after.Value.PausedSlices <= before.Value.PausedSlices))
                throw new InvalidOperationException("Generation A/B did not observe foreground suppression.");
            // With input released, prove the worker can finish its finite sweep.
            await WaitUntilAsync(() =>
            {
                var state = runtime.SnapshotGenerationIngestion();
                if (state is not { Running: true, TerminalFault: null, SliceFailures: 0 })
                    throw new InvalidOperationException("Generation A/B worker stopped.");
                return state.Value.CompletedSweeps > 0 &&
                    (!defaultMode || state.Value.Stored == runtime.AssetCount);
            }, TimeSpan.FromSeconds(defaultMode ? 90 : 60), "Generation A/B did not complete after browsing.");
            var final = runtime.SnapshotGenerationIngestion()!.Value;
            if (final.Stored != runtime.AssetCount || (!defaultMode && final.Deferred != 0))
                throw new InvalidOperationException("Generation A/B fixture coverage incomplete.");
            _metadata["generation.ab.stored"] = final.Stored.ToString(CultureInfo.InvariantCulture);
            _metadata["generation.ab.deferred"] = final.Deferred.ToString(CultureInfo.InvariantCulture);
            _metadata["generation.ab.paused_delta"] = (after.Value.PausedSlices - before.Value.PausedSlices).ToString(CultureInfo.InvariantCulture);
            _metadata["generation.ab.stored_during_browse"] = (after.Value.Stored - before.Value.Stored).ToString(CultureInfo.InvariantCulture);
        }
        else
        {
            if (after is not null) throw new InvalidOperationException("Unexpected baseline worker.");
            _metadata["generation.ab.stored"] = "0";
            _metadata["generation.ab.deferred"] = "0";
            _metadata["generation.ab.paused_delta"] = "0";
            _metadata["generation.ab.stored_during_browse"] = "0";
        }

        void WriteSamples(string name, List<double> samples)
        {
            samples.Sort();
            double P(double p) => samples[Math.Clamp((int)Math.Ceiling(samples.Count * p) - 1, 0, samples.Count - 1)];
            _metadata[$"generation.ab.{name}.n"] = samples.Count.ToString(CultureInfo.InvariantCulture);
            _metadata[$"generation.ab.{name}.p50_ms"] = P(.50).ToString("F3", CultureInfo.InvariantCulture);
            _metadata[$"generation.ab.{name}.p95_ms"] = P(.95).ToString("F3", CultureInfo.InvariantCulture);
            _metadata[$"generation.ab.{name}.max_ms"] = samples[^1].ToString("F3", CultureInfo.InvariantCulture);
        }
        WriteSamples("scroll", scrollTimes);
        WriteSamples("detail", detailTimes);
        _metadata["generation.ab.mode"] = mode;
        _metadata["generation.ab.result"] = "pass";
        Program.Host?.Log.Write("acceptance-stage", $"[metadata-825-viewer] mode={mode} scroll={scrollTimes.Count} detail={detailTimes.Count} stored={_metadata["generation.ab.stored"]} paused={_metadata["generation.ab.paused_delta"]}");
    }

    private async Task MeasureScrollAsync(
        Lumine.Viewer.ThumbnailViewerControl grid,
        long target)
    {
        var start =
            BenchmarkRecorder.CaptureStart();
        var failuresBefore =
            grid.Diagnostics.TileLoadFailures;

        grid.ScrollToAsset(target);

        await WaitForScrollTargetAsync(
            grid,
            target,
            TimeSpan.FromSeconds(30));

        _recorder.Complete(
            CoreMetricNames.ViewerFastScrollRefresh,
            start);

        // #536: one genuine physical Cold target can take >4 seconds while
        // Warm is <1.5s. Report the ACTUAL target tile's phase timings,
        // not misleading means for unrelated visible/obsolete tiles.
        // Log only the numeric index/durations, never private file names.
        var totalMilliseconds =
            System.Diagnostics.Stopwatch.GetElapsedTime(
                start.Timestamp).TotalMilliseconds;
        var phases = grid.GetReadyTileTiming(target);
        var targetPhases = phases is { } tile
            ? $"warm_bitmap={tile.WarmBitmap},"
              + $"attach_ms={tile.AttachToReadyMilliseconds:F1},"
              + $"metadata_ms={tile.MetadataMilliseconds:F1},"
              + $"source_ms={tile.ThumbnailSourceMilliseconds:F1},"
              + $"bitmap_ms={tile.BitmapAcquireMilliseconds:F1}"
            : "tile_phases=unavailable";
        // #634: the prior "source_ms" bundled queue admission, worker
        // starvation, source identity probing and native image evaluation.
        // Report the completed target tile's actual source sub-phases;
        // a cache hit or fixture provider may have no phase trace.
        var sourcePhases = phases is { } ready
            && ready.SourceTimings is { } work
                ? $",admission_ms={work.QueueAdmissionMilliseconds:F1}"
                  + $",worker_queue_ms={work.WorkerQueueMilliseconds:F1}"
                  + $",source_metadata_ms={work.SourceMetadataMilliseconds:F1}"
                  + $",key_wait_ms={work.SourceKeyWaitMilliseconds:F1}"
                  + $",native_setup_ms={work.NativeSetupMilliseconds:F1}"
                  + $",render_encode_ms={work.RenderEncodeMilliseconds:F1}"
                : ",source_phase=unavailable";
        // Associate costly native evaluation with the original image
        // type and size, without emitting any private path or file name.
        // Whitelist the format before writing it to prevent log injection
        // from untrusted source metadata.
        var sourceShape = phases is { } sourceTile
            && sourceTile.SourceFileBytes > 0
                ? $",source_format={SafeDiagnosticFormat(sourceTile.SourceFormat)}"
                  + $",source_megapixels={sourceTile.SourceRawPixels / 1_000_000.0:F1}"
                  + $",source_mib={sourceTile.SourceFileBytes / 1_048_576.0:F2}"
                : ",source_shape=unavailable";
        Program.Host?.Log.Write(
            "scroll-diagnostics",
            $"target={target},total_ms={totalMilliseconds:F1},{targetPhases}{sourcePhases}{sourceShape}");

        var failuresAfter =
            grid.Diagnostics.TileLoadFailures;

        if (failuresAfter != failuresBefore)
        {
            throw new InvalidOperationException(
                $"Visible tile failures increased while scrolling to {target:N0}.");
        }
    }

    private static string SafeDiagnosticFormat(string? format) =>
        format?.Trim().ToLowerInvariant() switch
        {
            "jpeg" or "jpg" => "jpeg",
            "png" => "png",
            "webp" => "webp",
            "gif" => "gif",
            "bmp" => "bmp",
            "tiff" or "tif" => "tiff",
            "heif" or "heic" => "heif",
            "avif" => "avif",
            _ => "other"
        };

    private async Task MeasureDetailAsync(
        Lumine.Viewer.DetailViewerControl detail,
        long assetCount)
    {
        var index =
            Math.Clamp(
                assetCount / 2,
                0,
                assetCount - 1);

        using (_recorder.Measure(
                   "acceptance.detail_preview"))
        {
            await detail.SelectAsync(index);
        }

        RequireHealthyDetail(
            detail,
            "detail preview");

        if (index + 1 < assetCount)
        {
            using (_recorder.Measure(
                       "acceptance.detail_next"))
            {
                await detail.SelectAsync(
                    index + 1);
            }

            RequireHealthyDetail(
                detail,
                "detail next");
        }

        using (_recorder.Measure(
                   "acceptance.detail_previous"))
        {
            await detail.SelectAsync(index);
        }

        RequireHealthyDetail(
            detail,
            "detail previous");

        using (_recorder.Measure(
                   "acceptance.detail_zoom"))
        {
            await detail.ZoomByAsync(1.25);
        }

        detail.PanBy(24, 16);
        detail.Fit();

        using (_recorder.Measure(
                   "acceptance.detail_actual_size"))
        {
            await detail.ActualSizeAsync();
        }

        RequireHealthyDetail(
            detail,
            "detail actual-size");

        _metadata["detail.actual_size_original"] =
            detail.IsOriginal
                ? "true"
                : "false";

        detail.Fit();
    }

    private async Task ExerciseLongBrowseAsync(
        Lumine.Viewer.ThumbnailViewerControl grid,
        Lumine.Viewer.DetailViewerControl detail,
        IReadOnlyList<long> targets,
        TimeSpan duration)
    {
        var started =
            System.Diagnostics.Stopwatch.StartNew();
        var iteration = 0;

        while (started.Elapsed < duration)
        {
            var target =
                targets[
                    iteration
                    % targets.Count];

            grid.ScrollToAsset(target);

            await WaitForScrollTargetAsync(
                grid,
                target,
                TimeSpan.FromSeconds(30));

            if ((iteration % 4) == 0)
            {
                await detail.SelectAsync(target);
                RequireHealthyDetail(
                    detail,
                    "long browse detail");
            }

            iteration++;

            await Task.Delay(100);
        }

        _metadata["browsing.long_iterations"] =
            iteration.ToString(
                CultureInfo.InvariantCulture);
    }

    private static Task WaitForScrollTargetAsync(
        Lumine.Viewer.ThumbnailViewerControl grid,
        long target,
        TimeSpan timeout) =>
        WaitUntilAsync(
            () =>
            {
                var first =
                    grid.FirstVisibleAssetIndex;
                var last =
                    grid.LastVisibleAssetIndex;

                return first is not null
                    && last is not null
                    && target >= first.Value
                    && target <= last.Value
                    && grid.IsAssetReady(target);
            },
            timeout,
            $"Grid did not settle near asset {target:N0}.");

    private static async Task WaitForGridReadyAsync(
        Lumine.Viewer.ThumbnailViewerControl grid,
        TimeSpan timeout)
    {
        await WaitUntilAsync(
            () =>
            {
                var diagnostics =
                    grid.Diagnostics;

                var required =
                    Math.Max(
                        1,
                        Math.Min(
                            4,
                            diagnostics.AttachedTiles));

                return diagnostics.AttachedTiles > 0
                    && diagnostics.ReadyTiles >= required
                    && diagnostics.TileLoadFailures == 0;
            },
            timeout,
            "Initial grid viewport did not become ready.");
    }

    private static void RequireHealthyDetail(
        Lumine.Viewer.DetailViewerControl detail,
        string operation)
    {
        if (detail.LoadState
            == Lumine.Viewer.ViewerDetailLoadState.Error)
        {
            throw new InvalidOperationException(
                $"{operation} ended in the Detail error state.");
        }
    }

    private static IReadOnlyList<long> CreateScrollTargets(
        long count)
    {
        if (count <= 1)
        {
            return [0];
        }

        return
        [
            0,
            count / 4,
            count / 2,
            (count * 3) / 4,
            count - 1,
            count / 2,
            0
        ];
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan timeout,
        string failureMessage)
    {
        var started =
            System.Diagnostics.Stopwatch.StartNew();

        while (!condition())
        {
            if (started.Elapsed >= timeout)
            {
                throw new TimeoutException(
                    failureMessage);
            }

            await Task.Delay(16);
        }
    }

    private void WriteViewerMetadata(
        Lumine.Viewer.ViewerRuntimeDiagnostics diagnostics)
    {
        _metadata["viewer.thumbnail_requests"] =
            diagnostics.ThumbnailRequests.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.thumbnail_requests_failed"] =
            diagnostics.ThumbnailRequestsFailed.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.thumbnail_requests_cancelled"] =
            diagnostics.ThumbnailRequestsCancelled.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.in_flight_thumbnail_requests"] =
            diagnostics.InFlightThumbnailRequests.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.active_bitmap_decodes"] =
            diagnostics.ActiveBitmapDecodes.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.tile_load_failures"] =
            diagnostics.TileLoadFailures.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.decoded_bitmap_entries"] =
            diagnostics.DecodedBitmapEntries.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.decoded_bitmap_bytes"] =
            diagnostics.DecodedBitmapBytes.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.peak_bitmap_decodes"] =
            diagnostics.PeakConcurrentBitmapDecodes.ToString(
                CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(
                diagnostics.LastTileLoadError))
        {
            _metadata["viewer.last_tile_load_error"] =
                NormalizeMetadataValue(
                    diagnostics.LastTileLoadError);
        }
    }

    private void WriteBackgroundTechnicalMetadata(
        ViewerTechnicalMetadataBatchDiagnostics diagnostics)
    {
        // Real representative-library Viewer traffic only: the queue is
        // accessed through the actual thumbnail adapter. Zero rows means no
        // new background metadata was necessary, not a performance pass.
        _metadata["viewer.metadata_background_queued"] =
            diagnostics.QueuedWrites.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_single_commits"] =
            diagnostics.SingleWriteCommits.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_batch_commits"] =
            diagnostics.CommittedBatches.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_batched_rows"] =
            diagnostics.BatchedRows.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_queue_to_sqlite_ticks"] =
            diagnostics.QueuedToSqliteServiceTicks.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_max_queue_to_sqlite_ticks"] =
            diagnostics.MaxQueuedToSqliteServiceTicks.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_queue_to_sqlite_samples"] =
            diagnostics.QueuedToSqliteServiceSamples.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_sqlite_service_ticks"] =
            diagnostics.SqliteServiceDurationTicks.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_max_sqlite_service_ticks"] =
            diagnostics.MaxSqliteServiceDurationTicks.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_sqlite_service_calls"] =
            diagnostics.SqliteServiceCalls.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_batch_accepted_rows"] =
            diagnostics.AcceptedBatchedRows.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_guard_rejected"] =
            diagnostics.RejectedWrites.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_cancelled_before_write"] =
            diagnostics.CanceledBeforeWrite.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_failed_groups"] =
            diagnostics.FailedGroups.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_peak_queue_depth"] =
            diagnostics.PeakPendingQueueDepth.ToString(CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_completed_write_latency_ticks"] =
            diagnostics.CompletedWriteLatencyTicks.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_max_completed_write_latency_ticks"] =
            diagnostics.MaxCompletedWriteLatencyTicks.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_batch_groups_2_to_8"] =
            diagnostics.BatchGroups2To8Rows.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_batch_groups_9_to_32"] =
            diagnostics.BatchGroups9To32Rows.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_batch_groups_33_to_64"] =
            diagnostics.BatchGroups33To64Rows.ToString(
                CultureInfo.InvariantCulture);
        _metadata["viewer.metadata_background_avoided_individual_commits"] =
            Math.Max(0, diagnostics.BatchedRows - diagnostics.CommittedBatches)
                .ToString(CultureInfo.InvariantCulture);

        var latencyBuckets = diagnostics.CompletedWriteLatencyBuckets;
        var upperBounds = ViewerTechnicalMetadataLatencyHistogram.UpperBoundsMs;
        for (var index = 0; index < latencyBuckets.Length; index++)
        {
            // The final bucket is strictly greater than 1000ms; each
            // preceding bucket is exclusive of all smaller upper bounds.
            var label = index == upperBounds.Length
                ? "over_1000"
                : "le_" + upperBounds[index].ToString(
                    CultureInfo.InvariantCulture);
            _metadata["viewer.metadata_background_latency_bucket_" + label + "_ms"] =
                latencyBuckets[index].ToString(CultureInfo.InvariantCulture);
        }

        // Report coarse percentile upper bounds, never synthetic exact p95/p99
        // values from the histogram. "no_samples" and "over_1000" are
        // deliberate non-numeric values with distinct acceptance meanings.
        _metadata["viewer.metadata_background_latency_p95_upper_bound_ms"] =
            ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(
                latencyBuckets, 95);
        _metadata["viewer.metadata_background_latency_p99_upper_bound_ms"] =
            ViewerTechnicalMetadataLatencyHistogram.PercentileUpperBoundMs(
                latencyBuckets, 99);
    }

    private void WriteImageMetadata(
        ThumbnailDiagnosticsSnapshot diagnostics)
    {
        _metadata["thumbnail.cache_hits"] =
            diagnostics.CacheHits.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.cache_misses"] =
            diagnostics.CacheMisses.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.generated"] =
            diagnostics.Generated.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.failed"] =
            diagnostics.Failed.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.source_opens"] =
            diagnostics.SourceOpens.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.source_open_cancellations"] =
            diagnostics.SourceOpenCancellations.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.metadata_probes"] =
            diagnostics.MetadataProbes.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.metadata_bytes_hashed"] =
            diagnostics.MetadataBytesHashed.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.metadata_fast_identity_hits"] =
            diagnostics.MetadataFastIdentityHits.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.metadata_ntfs_usn_identity_hits"] =
            diagnostics.MetadataNtfsUsnIdentityHits.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.metadata_windows_fileid_identity_hits"] =
            diagnostics.MetadataWindowsFileIdIdentityHits.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.metadata_full_hash_fallbacks"] =
            diagnostics.MetadataFullHashFallbacks.ToString(
                CultureInfo.InvariantCulture);
    }

    private void WriteMaintenanceMetadata(
        ThumbnailCacheMaintenanceDiagnosticsSnapshot diagnostics)
    {
        _metadata["thumbnail.maintenance_runs_scheduled"] =
            diagnostics.RunsScheduled.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_runs_started"] =
            diagnostics.RunsStarted.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_runs_completed"] =
            diagnostics.RunsCompleted.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_runs_cancelled"] =
            diagnostics.RunsCancelled.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_runs_failed"] =
            diagnostics.RunsFailed.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_foreground_preemptions"] =
            diagnostics.ForegroundPreemptions.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_files_deleted"] =
            diagnostics.FilesDeleted.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_bytes_deleted"] =
            diagnostics.BytesDeleted.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_interrupted_writes_deleted"] =
            diagnostics.InterruptedWritesDeleted.ToString(
                CultureInfo.InvariantCulture);
        _metadata["thumbnail.maintenance_last_bytes_after"] =
            diagnostics.LastBytesAfter.ToString(
                CultureInfo.InvariantCulture);

        if (!string.IsNullOrWhiteSpace(
                diagnostics.LastError))
        {
            _metadata["thumbnail.maintenance_last_error"] =
                NormalizeMetadataValue(
                    diagnostics.LastError);
        }
    }

    internal static bool HasTrackedSourceMutation(
        Lumine.Library.LibrarySyncDiagnostics diagnostics) =>
        diagnostics.Upserts != 0
        || diagnostics.Deletes != 0
        || diagnostics.RenameOperations != 0;

    private void WriteSyncMetadata(
        Lumine.Library.LibrarySyncDiagnostics diagnostics)
    {
        _metadata["filesystem.events_observed"] =
            diagnostics.EventsObserved.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.events_applied"] =
            diagnostics.EventsApplied.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.events_coalesced"] =
            diagnostics.EventsCoalesced.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.overflows"] =
            diagnostics.Overflows.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.rename_operations"] =
            diagnostics.RenameOperations.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.deletes"] =
            diagnostics.Deletes.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.upserts"] =
            diagnostics.Upserts.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.reconciliations"] =
            diagnostics.Reconciliations.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.reconcile_failures"] =
            diagnostics.ReconcileFailures.ToString(
                CultureInfo.InvariantCulture);
        _metadata["filesystem.max_apply_latency_ms"] =
            diagnostics.MaxApplyLatencyMs.ToString(
                "F3",
                CultureInfo.InvariantCulture);
        _metadata["filesystem.queue_depth"] =
            diagnostics.QueueDepth.ToString(
                CultureInfo.InvariantCulture);
    }

    private void WriteCacheMetadata(
        string prefix,
        ThumbnailCacheStats stats)
    {
        _metadata[$"{prefix}.files"] =
            stats.FileCount.ToString(
                CultureInfo.InvariantCulture);
        _metadata[$"{prefix}.bytes"] =
            stats.TotalBytes.ToString(
                CultureInfo.InvariantCulture);
        _metadata[$"{prefix}.interrupted_writes"] =
            stats.InterruptedWriteCount.ToString(
                CultureInfo.InvariantCulture);
    }

    private static string HashPath(
        string path)
    {
        var normalized =
            Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(path))
            .ToUpperInvariant();

        return Convert.ToHexString(
                SHA256.HashData(
                    Encoding.UTF8.GetBytes(
                        normalized)))
            .ToLowerInvariant();
    }

    private void RecordFailure(
        Exception exception)
    {
        _metadata["acceptance.failure_type"] =
            exception.GetType().Name;
        _metadata["acceptance.failure"] =
            NormalizeMetadataValue(
                exception.Message);
    }

    private static string NormalizeMetadataValue(
        string value) =>
        value
            .Replace(
                '\r',
                ' ')
            .Replace(
                '\n',
                ' ')
            .Trim();
}
