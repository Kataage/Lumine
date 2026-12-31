using Avalonia.Controls;
using Avalonia.Threading;

namespace Lumine.Viewer.Smoke;

internal static class ObservationEpochSmoke
{
    internal static async Task RunAsync(string thumbnailPath)
    {
        var provider = new Provider(thumbnailPath);
        await using var session = new ViewerSession(
            new DirectFixtureAssetProvider(2), provider,
            new ViewerOptions { PrefetchRows = 0 });
        var viewer = new ThumbnailViewerControl(session);
        var window = new Window { Width = 800, Height = 700, Content = viewer };
        window.Show();
        try
        {
            await UntilAsync(() => viewer.GetReadyTileTiming(0) is not null
                && viewer.GetReadyTileTiming(1) is not null);
            var durableTiming = viewer.GetReadyTileTiming(1);
            var weakBaseline = provider.WeakRequests;
            var strongBaseline = provider.StrongRequests;
            var asset0 = await session.GetAssetAsync(0);
            var asset1 = await session.GetAssetAsync(1);
            // Descriptor for offscreen resident: no source wait is involved.
            viewer.RegisterWarmPresentationForSmoke(50, asset0,
                new ViewerThumbnail("retired", thumbnailPath, 1, 1) { SessionObservationEpoch = 0 });
            viewer.RegisterWarmPresentationForSmoke(51, asset1,
                new ViewerThumbnail("durable", thumbnailPath, 1, 1));
            if (!viewer.IsAssetWarmForSmoke(50) || !viewer.IsAssetWarmForSmoke(51))
                throw new InvalidOperationException("Observation fixture descriptors missing.");

            provider.Advance();
            // No scroll, ordinary catalog event, or layout change is necessary.
            await UntilAsync(() => provider.WeakRequests > weakBaseline
                && viewer.GetReadyTileTiming(0) is not null
                && !viewer.IsAssetWarmForSmoke(50),
                () => FormattableString.Invariant($"First epoch: weak={provider.WeakRequests}/{weakBaseline} strong={provider.StrongRequests}/{strongBaseline} ready={viewer.GetReadyTileTiming(0) is not null} stale={viewer.IsAssetWarmForSmoke(50)}"));
            if (provider.WeakRequests != weakBaseline + 1 || provider.StrongRequests != strongBaseline || viewer.GetReadyTileTiming(1) != durableTiming
                || !viewer.IsAssetWarmForSmoke(51))
                throw new InvalidOperationException("Reconciliation invalidated durable presentation.");

            viewer.RegisterWarmPresentationForSmoke(52, asset0,
                new ViewerThumbnail("late", thumbnailPath, 1, 1) { SessionObservationEpoch = 0 });
            if (viewer.IsAssetWarmForSmoke(52))
                throw new InvalidOperationException("Late old-epoch descriptor was admitted.");

            provider.Advance();
            await UntilAsync(() => provider.WeakRequests > weakBaseline + 1
                && viewer.GetReadyTileTiming(0) is not null,
                () => FormattableString.Invariant($"Second epoch: weak={provider.WeakRequests}/{weakBaseline} strong={provider.StrongRequests}/{strongBaseline} ready={viewer.GetReadyTileTiming(0) is not null}"));
            if (provider.WeakRequests != weakBaseline + 2 || provider.StrongRequests != strongBaseline)
                throw new InvalidOperationException("Stable tile was restarted after reconciliation end.");
        }
        finally
        {
            viewer.PrepareForDetach();
            window.Close();
            Dispatcher.UIThread.RunJobs();
            await viewer.DrainBitmapReleasesAsync();
        }
        Console.WriteLine("Observation epoch mounted retirement OK");
    }

    private static async Task UntilAsync(Func<bool> predicate, Func<string>? diagnostic = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (!predicate())
            {
                timeout.Token.ThrowIfCancellationRequested();
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10, timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new InvalidOperationException(diagnostic?.Invoke() ?? "Initial tile readiness failed.");
        }
    }

    private sealed class Provider(string path) : IViewerThumbnailObservationProvider
    {
        private readonly object _gate = new();
        private long _epoch;
        private TaskCompletionSource<long>? _waiter;
        private int _weakRequests;
        private int _strongRequests;
        public int WeakRequests => Volatile.Read(ref _weakRequests);
        public int StrongRequests => Volatile.Read(ref _strongRequests);
        public long? ObservationEpoch => Interlocked.Read(ref _epoch);
        public bool CanObserveChanges => true;

        public Task<long> WaitForObservationChangeAsync(long observedEpoch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (observedEpoch != _epoch) return Task.FromResult(_epoch);
                _waiter ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _waiter.Task.WaitAsync(token);
            }
        }

        public void Advance()
        {
            lock (_gate)
            {
                var epoch = Interlocked.Increment(ref _epoch);
                _waiter?.TrySetResult(epoch);
                _waiter = null;
            }
        }

        public ValueTask<ViewerThumbnail> RequestAsync(ViewerAsset asset,
            ViewerThumbnailPriority priority, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (asset.Id == 1)
            {
                Interlocked.Increment(ref _weakRequests);
                var epoch = Interlocked.Read(ref _epoch);
                return ValueTask.FromResult(new ViewerThumbnail(
                    FormattableString.Invariant($"weak-{epoch}"), path, 1, 1)
                    { SessionObservationEpoch = epoch });
            }

            Interlocked.Increment(ref _strongRequests);
            return ValueTask.FromResult(new ViewerThumbnail("strong", path, 1, 1));
        }
    }
}
