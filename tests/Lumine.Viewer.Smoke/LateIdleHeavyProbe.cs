using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Lumine.Core;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

// Actual libvips 20 MB PNG source pipeline, default Viewer geometry/resource
// budgets, identical 2-worker arm. Diagnostic-only; no physical claim.
internal static class LateIdleHeavyProbe
{
    public static async Task RunAsync(string mode)
    {
        string root = Environment.GetEnvironmentVariable("LUMINE_LATE_HEAVY_ROOT")
            ?? throw new ArgumentException("Required fixture root");
        if (mode == "verify")
        {
            await HeavyProvider.VerifyAsync(root);
            Console.WriteLine("HEAVY_FIXTURE_VERIFIED");
            return;
        }
        await using var heavy = await HeavyProvider.CreateAsync(root);
        if (mode == "prepare")
        {
            Console.WriteLine("HEAVY_FIXTURE_PREPARED");
            return;
        }
        var parts = mode.Split('-');
        if (parts.Length != 3 || parts[0] is not ("A" or "B" or "C") ||
            parts[1] is not ("fixed" or "dense") || parts[2] is not ("normal" or "late"))
            throw new ArgumentException("Invalid heavy probe mode");
        ThumbnailViewerControl.DiagnosticRecoverNearIdleOffset = parts[0] is "B" or "C";
        ThumbnailViewerControl.DiagnosticRecoverNearBeforeFar = parts[0] == "C";
        await using var headless = HeadlessUnitTestSession.StartNew(typeof(TestApplication));
        var measurement = await headless.Dispatch(async () =>
        {
            var gate = new ResultGate(heavy, hold: parts[2] == "late");
            var options = ViewerOptions.FromResourcePolicy(CoreResourcePolicy.Default);
            await using var session = new ViewerSession(heavy, gate, options);
            var viewer = new ThumbnailViewerControl(session, ViewerLayoutMode.Grid, parts[1] == "dense" ? 0 : 1);
            var window = new Window { Width = 1200, Height = 850, Content = viewer };
            var timer = Stopwatch.StartNew();
            window.Show();
            try
            {
                await WaitAsync(() => gate.ForegroundStarted > 0 && gate.BackgroundStarted > 0, timer, 2000);
                var initialColumns = viewer.Columns;
                if (initialColumns != (parts[1] == "fixed" ? 6 : 9)) throw new InvalidOperationException("unexpected initial columns");
                if (gate.Hold)
                    await WaitAsync(() => viewer.DiagnosticLateIdleMissTarget >= 0, timer, 4500);
                var missTarget = viewer.DiagnosticLateIdleMissTarget;
                var releasedAt = timer.Elapsed.TotalMilliseconds;
                var gateCompleted = gate.ForegroundRendered;
                var gateState = viewer.Diagnostics;
                var gateEligible = viewer.LookaheadDiagnostics.EligibleForPredecode;
                var gateDecoded = viewer.LookaheadDiagnostics.BitmapsPredecoded;
                var first = viewer.FirstVisibleAssetIndex;
                var last = viewer.LastVisibleAssetIndex;
                var target = missTarget >= 0 ? missTarget :
                    ((last ?? 0) / initialColumns + 1) * initialColumns;
                var scheduled = viewer.LookaheadDiagnostics.Scheduled;
                gate.Release();
                var readyObserved = await WaitAsync(() => viewer.ViewportReadiness is { VisibleTiles: > 0, UnreadyTiles: 0 }, timer, 10000);
                var readyMs = timer.Elapsed.TotalMilliseconds;
                await WaitAsync(() => timer.ElapsedMilliseconds >= 10000, timer, 10500);
                var idle = viewer.Diagnostics;
                var idleProvider = heavy.Diagnostics;
                var sourceComplete = viewer.LookaheadDiagnostics.SourcePrefetchCompleted;
                var idleRows = viewer.IdleProgressiveRowsPreparedForSmoke;
                var near = new List<long>();
                var after = new List<long>();
                var geometryMatched = first == viewer.FirstVisibleAssetIndex && last == viewer.LastVisibleAssetIndex &&
                    initialColumns == viewer.Columns && scheduled == viewer.LookaheadDiagnostics.Scheduled;
                var targetValid = last.HasValue && target > last.Value && target + 1 < viewer.AssetCount;
                if (targetValid)
                {
                    for (long i = target; i < Math.Min(target + initialColumns, viewer.AssetCount); i++)
                        if (viewer.IsAssetWarmForSmoke(i)) near.Add(i);
                    for (long i = target + initialColumns; i < viewer.AssetCount; i++)
                        if (viewer.IsAssetWarmForSmoke(i)) after.Add(i);
                }
                bool exactReuse = false;
                bool targetAlreadyReady = false;
                bool scrollReady = false;
                double? scrollReadyMs = null;
                if (targetValid && readyObserved)
                {
                    var next = target + 1;
                    targetAlreadyReady = viewer.IsAssetReady(next);
                    var scrollClock = Stopwatch.StartNew();
                    viewer.ScrollToAsset(next);
                    scrollReady = await WaitAsync(() => viewer.IsAssetReady(next), timer, 11500);
                    scrollReadyMs = scrollClock.Elapsed.TotalMilliseconds;
                    exactReuse = viewer.GetReadyTileTiming(next) is { WarmBitmap: true };
                }
                return new
                {
                    mode, initialColumns, first, last, target, targetValid, geometryMatched, scheduled,
                    missed = missTarget >= 0, missTarget, releasedAt, gateCompleted,
                    gateEligible, gateDecoded, gateAttached = gateState.AttachedTiles, gateReady = gateState.ReadyTiles,
                    readyObserved, readyMs, near, after, idleRows, sourceComplete,
                    earlyNearestRows = viewer.DiagnosticEarlyNearestRows,
                    idlePending = idle.InFlightThumbnailRequests, idleDecodes = idle.ActiveBitmapDecodes,
                    idleBitmapEntries = idle.DecodedBitmapEntries, idleBitmapBytes = idle.DecodedBitmapBytes,
                    options.DecodedBitmapEntryLimit, options.DecodedBitmapByteLimit,
                    targetAlreadyReady, scrollReady, scrollReadyMs, exactReuse,
                    foreground = gate.ForegroundStarted, background = gate.BackgroundStarted,
                    idleProvider, provider = heavy.Diagnostics
                };
            }
            finally
            {
                gate.Release();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
        var output = Environment.GetEnvironmentVariable("LUMINE_LATE_HEAVY_OUTPUT")
            ?? throw new ArgumentException("Required numeric output path");
        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, measurement);
        Console.WriteLine("HEAVY_LATE_IDLE_MEASURED");
    }

    private static async Task<bool> WaitAsync(Func<bool> ready, Stopwatch timer, long deadlineMs)
    {
        while (!ready() && timer.ElapsedMilliseconds < deadlineMs)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        return ready();
    }

    // Hold only completed foreground thumbnail results, not pipeline
    // workers or background operations. This lets real source work
    // proceed while the initial readiness window is missed. Never delay
    // the real 20 MB reads or introduce a favorable cache prefill.
    private sealed class ResultGate(HeavyProvider heavy, bool hold) : IViewerThumbnailProvider
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _foreground;
        private int _background;
        private int _rendered;
        public bool Hold => hold;
        public int ForegroundStarted => Volatile.Read(ref _foreground);
        public int BackgroundStarted => Volatile.Read(ref _background);
        public int ForegroundRendered => Volatile.Read(ref _rendered);
        public void Release() => _release.TrySetResult();

        public async ValueTask<ViewerThumbnail> RequestAsync(
            ViewerAsset asset, ViewerThumbnailPriority priority,
            CancellationToken cancellationToken = default)
        {
            bool foreground = priority != ViewerThumbnailPriority.Background;
            if (foreground) Interlocked.Increment(ref _foreground);
            else Interlocked.Increment(ref _background);
            var result = await heavy.RequestAsync(asset, priority, cancellationToken).ConfigureAwait(false);
            if (foreground)
            {
                Interlocked.Increment(ref _rendered);
                if (hold) await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
    }
}
