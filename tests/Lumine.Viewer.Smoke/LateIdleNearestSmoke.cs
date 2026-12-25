using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Lumine.Core;
using Lumine.Viewer;

namespace Lumine.Viewer.Smoke;

// Mounted regression for the actual product path, with foreground and
// source gates that force the original initial readiness window to miss.
internal static class LateIdleNearestSmoke
{
    public static async Task RunAsync(string thumbnailPath, string mode)
    {
        if (mode is not ("late" or "normal" or "move" or "detach"))
            throw new ArgumentException("Invalid late idle smoke mode");
        await using var headless = HeadlessUnitTestSession.StartNew(typeof(TestApplication));
        await headless.Dispatch(async () =>
        {
            var provider = new GateProvider(thumbnailPath);
            await using var session = new ViewerSession(
                new DirectFixtureAssetProvider(1000), provider,
                new ViewerOptions
                {
                    TileWidth = 120, TileHeight = 120, TileSpacing = 8,
                    PrefetchRows = 2, PrefetchDelay = TimeSpan.FromMilliseconds(1),
                    DecodedBitmapEntryLimit = 512, DecodedBitmapByteLimit = 512L * 1024 * 1024
                });
            var viewer = new ThumbnailViewerControl(session);
            var window = new Window { Width = 900, Height = 600, Content = viewer };
            var timer = Stopwatch.StartNew();
            window.Show();
            try
            {
                await WaitAsync(() => provider.Foreground > 0 && provider.Background > 0, timer, 1500);
                Require(viewer.Diagnostics.ReadyTiles < viewer.Diagnostics.AttachedTiles, "foreground gate did not hold");
                if (mode != "normal")
                {
                    await WaitAsync(() => viewer.LateLookaheadAdmissionMissTargetForSmoke >= 0, timer, 4200);
                    Require(viewer.LookaheadDiagnostics.EligibleForPredecode == 0 &&
                        viewer.LookaheadDiagnostics.BitmapsPredecoded == 0, "initial admission was not missed");
                }
                var target = mode == "normal"
                    ? ((viewer.LastVisibleAssetIndex ?? 0) / viewer.Columns + 1) * viewer.Columns
                    : viewer.LateLookaheadAdmissionMissTargetForSmoke;
                var columns = viewer.Columns;
                var scheduled = viewer.LookaheadDiagnostics.Scheduled;
                var first = viewer.FirstVisibleAssetIndex;
                var last = viewer.LastVisibleAssetIndex;
                var missedAt = timer.Elapsed.TotalMilliseconds;
                Require(target > last && target + columns < viewer.AssetCount && columns > 1, "target not offscreen");
                if (mode == "move")
                {
                    viewer.ScrollToAsset(310);
                    Dispatcher.UIThread.RunJobs();
                }
                if (mode == "detach")
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
                provider.Release();
                if (mode is "normal" or "late")
                {
                    await WaitAsync(() => viewer.LookaheadDiagnostics.SourcePrefetchCompleted > 0 &&
                        viewer.Diagnostics.ReadyTiles == viewer.Diagnostics.AttachedTiles &&
                        viewer.Diagnostics.AttachedTiles > 0, timer, 4900);
                }
                // Keep the original 10s idle gate, including after movement.
                await WaitAsync(() => timer.ElapsedMilliseconds >= 10000, timer, 10500);
                Require(session.Diagnostics.InFlightThumbnailRequests == 0 &&
                    session.Diagnostics.ActiveBitmapDecodes == 0, "idle work did not drain");
                var idlePending = session.Diagnostics.InFlightThumbnailRequests;
                var idleDecodes = session.Diagnostics.ActiveBitmapDecodes;
                int warm = Enumerable.Range(0, columns).Count(i => viewer.IsAssetWarmForSmoke(target + i));
                var forward = Enumerable.Range(columns, columns * 20).Count(i => viewer.IsAssetWarmForSmoke(target + i));
                bool exactReuse = false;
                if (mode is "late" or "normal")
                {
                    Require(viewer.FirstVisibleAssetIndex == first && viewer.LastVisibleAssetIndex == last &&
                        viewer.LookaheadDiagnostics.Scheduled == scheduled, "viewport changed during idle");
                    Require(viewer.IdleProgressiveRowsPreparedForSmoke > 0, "idle progressive path never executed");
                    var next = target + 1;
                    Require(!viewer.IsAssetReady(next), "target already foreground-ready");
                    viewer.ScrollToAsset(next);
                    await WaitAsync(() => viewer.IsAssetReady(next), timer, 11500);
                    exactReuse = viewer.GetReadyTileTiming(next) is { WarmBitmap: true };
                }
                else
                {
                    Require(warm == 0, "obsolete target retained a warm descriptor");
                    if (mode == "move") Require(viewer.FirstVisibleAssetIndex >= 250, "movement did not land");
                }
                Console.WriteLine("LATE_IDLE_JSON " + JsonSerializer.Serialize(new
                {
                    mode, target, columns, first, last, scheduled, missedAt, warm, forward, exactReuse,
                    idleRows = viewer.IdleProgressiveRowsPreparedForSmoke,
                    earlyNearestRows = viewer.EarlyNearestRowsAttemptedForSmoke,
                    pending = idlePending, activeDecodes = idleDecodes,
                    backgroundRequests = provider.Background, foregroundRequests = provider.Foreground
                }));
                if (mode == "normal") Require(warm == columns && exactReuse, "normal adjacent warm control failed");
                if (mode == "late") Require(warm == columns && exactReuse && viewer.EarlyNearestRowsAttemptedForSmoke == 1, "late exact adjacent reuse or early attempt failed");
                if (mode == "normal") Require(viewer.EarlyNearestRowsAttemptedForSmoke == 0, "normal admission unexpectedly used fallback");
                Console.WriteLine($"[viewer-805-nearest] PASS {mode}");
                return 0;
            }
            finally
            {
                provider.Release();
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        }, CancellationToken.None);
    }

    private static void Require(bool value, string label)
    {
        if (!value) throw new InvalidOperationException(label);
    }

    private static async Task WaitAsync(Func<bool> ready, Stopwatch timer, long deadlineMs)
    {
        while (!ready() && timer.ElapsedMilliseconds < deadlineMs)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Require(ready(), $"checkpoint timeout at {timer.ElapsedMilliseconds} ms (deadline {deadlineMs})");
    }

    private sealed class GateProvider(string path) : IViewerThumbnailProvider
    {
        private readonly byte[] _payload = File.ReadAllBytes(path);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _foreground;
        private int _background;
        public int Foreground => Volatile.Read(ref _foreground);
        public int Background => Volatile.Read(ref _background);
        public void Release() => _release.TrySetResult();

        public async ValueTask<ViewerThumbnail> RequestAsync(
            ViewerAsset asset, ViewerThumbnailPriority priority,
            CancellationToken cancellationToken = default)
        {
            if (priority == ViewerThumbnailPriority.Background) Interlocked.Increment(ref _background);
            else Interlocked.Increment(ref _foreground);
            await _release.Task.WaitAsync(cancellationToken);
            return new ViewerThumbnail($"late-idle-{asset.Id}", path, 1, 1, EncodedBytes: _payload);
        }
    }
}
