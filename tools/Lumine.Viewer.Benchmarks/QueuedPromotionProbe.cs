using System.Diagnostics;
using System.Text.Json;
using Lumine.Core;

namespace Lumine.Viewer.Benchmarks;

// Real source provider and unmodified product queues. No test-only worker holds,
// artificial delay, queue mutation, or extra source task. All trials drain.
internal static class QueuedPromotionProbe
{
    internal static async Task RunAsync(string root, string output, bool prepare, bool verify)
    {
        if (verify)
        {
            await HeavyProvider.VerifyAsync(root);
            return;
        }

        if (prepare)
        {
            await using var fixtures = await HeavyProvider.CreateAsync(root);
            return;
        }

        var records = new List<object>(8);
        for (var trial = 1; trial <= 8; trial++)
        {
            await using var provider = await HeavyProvider.CreateAsync(root);
            await using var session = new ViewerSession(provider, provider,
                ViewerOptions.FromResourcePolicy(CoreResourcePolicy.Default));
            var blockers = Math.Min(provider.Workers, 12);
            var tasks = new List<Task<ViewerThumbnail>>(blockers + 10);
            for (var i = 0; i < blockers; i++)
            {
                var asset = await session.GetAssetAsync(i);
                tasks.Add(session.GetThumbnailAsync(asset, ViewerThumbnailPriority.Foreground).AsTask());
            }

            // At least the general workers must all have started. Reserved
            // interactive capacity may borrow or remain idle by design.
            var waitStarted = Stopwatch.GetTimestamp();
            var generalWorkers = Math.Max(1, provider.Workers - provider.ReservedWorkers);
            while (provider.Queues.ActiveWorkers < generalWorkers &&
                   Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds < 80 &&
                   tasks.Any(static t => !t.IsCompleted))
                await Task.Delay(1);
            var target = await session.GetAssetAsync(30);
            var background = session.GetThumbnailAsync(target, ViewerThumbnailPriority.Background).AsTask();
            tasks.Add(background);
            var before = provider.Queues;
            var beforeActive = provider.ActiveWork;
            var beforeWaiters = session.SnapshotInFlightRequests().SingleOrDefault(x => x.AssetId == target.Id);
            var promotedAt = Stopwatch.GetTimestamp();
            var foreground = session.GetThumbnailAsync(target, ViewerThumbnailPriority.Foreground).AsTask();
            tasks.Add(foreground);
            var after = provider.Queues;
            var afterActive = provider.ActiveWork;
            var afterWaiters = session.SnapshotInFlightRequests().SingleOrDefault(x => x.AssetId == target.Id);
            var eligible = before.BackgroundQueued == 1 && before.ActiveWorkers >= generalWorkers &&
                !beforeActive.Any(x => x.AssetId == target.Id) && beforeWaiters.Waiters == 1 &&
                afterWaiters.Waiters == 2 && !afterActive.Any(x => x.AssetId == target.Id);

            var order = new List<int>(8);
            for (var i = 40; i < 48; i++)
            {
                var asset = await session.GetAssetAsync(i);
                var pending = session.GetThumbnailAsync(asset, ViewerThumbnailPriority.Foreground).AsTask();
                tasks.Add(pending);
                order.Add(i + 1);
            }

            await Task.WhenAll(tasks);
            var elapsed = Stopwatch.GetElapsedTime(promotedAt).TotalMilliseconds;
            if (background.Result.CacheKey != foreground.Result.CacheKey
                || background.Result.EncodedBytes is not { } originalBytes
                || foreground.Result.EncodedBytes is not { } sharedBytes
                || !originalBytes.AsSpan().SequenceEqual(sharedBytes))
                throw new InvalidOperationException("Coalesced foreground did not share exact result identity.");
            var state = session.Diagnostics;
            if (state.ThumbnailRequestsFailed != 0 || state.InFlightThumbnailRequests != 0)
                throw new InvalidOperationException("Source work failed or did not drain.");
            records.Add(new
            {
                trial, eligible, target = target.Id, provider.Workers, provider.ReservedWorkers,
                before, after, beforeActive, afterActive, beforeWaiters, afterWaiters,
                postPromotionForegroundIds = order, elapsedToDrainMs = elapsed,
                sources = session.SourceRequestsByPriority, provider = provider.Diagnostics
            });
            Console.WriteLine(FormattableString.Invariant(
                $"[queued-promotion] trial={trial} eligible={eligible} before_bg={before.BackgroundQueued} after_bg={after.BackgroundQueued} before_fg={before.ForegroundQueued} after_fg={after.ForegroundQueued} before_waiters={beforeWaiters.Waiters} after_waiters={afterWaiters.Waiters} target={target.Id}"));
        }

        await using var file = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await JsonSerializer.SerializeAsync(file, records);
    }
}
