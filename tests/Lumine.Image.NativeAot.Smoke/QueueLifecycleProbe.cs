using System.Diagnostics;
using Lumine.Core;
using Lumine.Image;
using System.Security.Cryptography;

internal static class QueueLifecycleProbe
{
    private static readonly int[] OlderIndices = [1, 2];
    private static readonly int[] DeadIndices = [3, 4];
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static ThumbnailPipeline Create(string root, int workers, ThumbnailStorageMode mode = ThumbnailStorageMode.MemoryOnly) =>
        new(new ThumbnailCache(root), new ThumbnailPipelineOptions
        {
            WorkerCount = workers, QueueCapacity = 4, InteractiveQueueCapacity = 4, StorageMode = mode
        });

    internal static async Task RunAsync(string root)
    {
        ThumbnailAdmissionContractSmoke.Run();
        var source = new ThumbnailSource[7];
        for (var i = 0; i < source.Length; i++)
        {
            var info = new FileInfo(Path.Combine(root, $"source-{i}.png"));
            Require(info.Length is > 19_000_000 and < 22_000_000, "Wrong source fixture.");
            using var snap = await ImageSourceSnapshot.OpenAsync(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks).ConfigureAwait(false);
            source[i] = new ThumbnailSource(i + 1, 1, info.FullName, info.Length, info.LastWriteTimeUtc.Ticks).WithMetadata(snap.Metadata);
        }
        var expected = new string[source.Length];
        await using (var pipeline = Create(Path.Combine(root, "prime"), 2))
            for (var i = 0; i < source.Length; i++)
                expected[i] = Hash(await pipeline.RequestAsync(source[i], ThumbnailProfiles.GridSmall).ConfigureAwait(false));

        foreach (var workers in new[] { 1, 4 })
        {
            var eligible = 0;
            for (var trial = 0; trial < 20 && eligible < 8; trial++)
            {
                await using var pipeline = Create(Path.Combine(root, "interactive"), workers);
                using var canceled = new CancellationTokenSource();
                var active = pipeline.RequestAsync(source[0], ThumbnailProfiles.GridSmall, ThumbnailPriority.Interactive);
                var start = Stopwatch.GetTimestamp();
                while (!pipeline.SnapshotActiveWork().Any(static x => x.Priority == ThumbnailPriority.Interactive)
                    && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 500)
                    await Task.Yield();
                var older = OlderIndices.Select(i => pipeline.RequestAsync(source[i], ThumbnailProfiles.GridSmall, ThumbnailPriority.Interactive)).ToArray();
                var dead = DeadIndices.Select(i => pipeline.RequestAsync(source[i], ThumbnailProfiles.GridSmall,
                    ThumbnailPriority.Interactive, canceled.Token)).ToArray();
                var generic = pipeline.RequestAsync(source[6], ThumbnailProfiles.GridSmall, ThumbnailPriority.Background);
                var full = pipeline.QueueSnapshot.InteractiveQueued == 4
                    && pipeline.SnapshotActiveWork().Any(static x => x.Priority == ThumbnailPriority.Interactive);
                canceled.Cancel();
                var before = pipeline.QueueSnapshot.InteractiveQueued;
                var target = pipeline.RequestAsync(source[5], ThumbnailProfiles.GridSmall, ThumbnailPriority.Interactive);
                var after = pipeline.QueueSnapshot.InteractiveQueued;
                Require(Hash(await active.ConfigureAwait(false)) == expected[0], "Interactive active output changed.");
                for (var i = 0; i < older.Length; i++) Require(Hash(await older[i].ConfigureAwait(false)) == expected[i+1], "Older interactive output changed.");
                Require(Hash(await target.ConfigureAwait(false)) == expected[5], "Interactive target output changed.");
                Require(Hash(await generic.ConfigureAwait(false)) == expected[6], "Generic queue output changed.");
                foreach (var task in dead)
                {
                    try
                    {
                        _ = await task.ConfigureAwait(false);
                        Require(!full || before != 4, "Canceled queued interactive request completed.");
                    }
                    catch (OperationCanceledException) { }
                }
                await AssertDrainAsync(pipeline).ConfigureAwait(false);
                if (!full || before != 4)
                {
                    Console.WriteLine($"[queue-race-interactive-excluded] workers={workers} trial={trial}");
                    continue;
                }
                Require(after <= 3 && pipeline.Diagnostics.SourceOpens == 5 && pipeline.Diagnostics.Generated == 5,
                    "Interactive reclaim failed or consumed canceled native work.");
                eligible++;
                Console.WriteLine($"[queue-race-interactive] workers={workers} eligible={eligible} queued_before={before} queued_after={after} exact=PASS");
            }
            Require(eligible == 8, "Insufficient interactive pressure eligibility.");
        }

        var borrowedObserved = 0;
        for (var trial = 0; trial < 6; trial++)
        {
            await using var pipeline = Create(Path.Combine(root, "borrow"), 4);
            using var canceled = new CancellationTokenSource();
            var work = Enumerable.Range(0, 24).Select(i =>
            {
                var item = source[i % source.Length] with { AssetId = i + 100 };
                return pipeline.RequestAsync(item, ThumbnailProfiles.GridSmall, ThumbnailPriority.Background,
                    i % 3 == 0 ? canceled.Token : CancellationToken.None);
            }).ToArray();
            var start = Stopwatch.GetTimestamp();
            while (!pipeline.SnapshotActiveWork().Any(static x => x.BorrowedInteractiveWorker)
                && !work.All(static task => task.IsCompleted) && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 2000)
                await Task.Delay(1).ConfigureAwait(false);
            if (pipeline.SnapshotActiveWork().Any(static x => x.BorrowedInteractiveWorker)) borrowedObserved++;
            canceled.Cancel();
            var foreground = pipeline.RequestAsync(source[5] with { AssetId = 200 }, ThumbnailProfiles.GridSmall);
            var interactive = pipeline.RequestAsync(source[6] with { AssetId = 201 }, ThumbnailProfiles.GridSmall, ThumbnailPriority.Interactive);
            Require(Hash(await foreground.ConfigureAwait(false)) == expected[5] && Hash(await interactive.ConfigureAwait(false)) == expected[6],
                "Borrow/preempt new output changed.");
            for (var i = 0; i < work.Length; i++)
            {
                try { Require(Hash(await work[i].ConfigureAwait(false)) == expected[i % source.Length], "Borrowed/background output changed."); }
                catch (OperationCanceledException) when (i % 3 == 0) { }
            }
            await AssertDrainAsync(pipeline).ConfigureAwait(false);
        }
        Require(borrowedObserved > 0, "Reserved worker borrowing was not observed.");
        Console.WriteLine($"[queue-race-borrow] trials=6 observed={borrowedObserved} exact=PASS");

        foreach (var mode in new[] { ThumbnailStorageMode.MemoryOnly, ThumbnailStorageMode.PersistentDisk })
        for (var trial = 0; trial < 8; trial++)
        {
            var pipeline = Create(Path.Combine(root, $"dispose-{mode}-{trial}"), trial % 2 == 0 ? 1 : 4, mode);
            using var canceled = new CancellationTokenSource();
            var work = Enumerable.Range(0, 14).Select(i =>
            {
                var item = source[i % source.Length] with { AssetId = i + 300 };
                return pipeline.RequestAsync(item, ThumbnailProfiles.GridSmall, i % 2 == 0 ? ThumbnailPriority.Background : ThumbnailPriority.Foreground,
                    i % 3 == 0 ? canceled.Token : CancellationToken.None);
            }).ToList();
            canceled.Cancel();
            work.Add(pipeline.RequestAsync(source[5] with { AssetId = 400 }, ThumbnailProfiles.GridSmall));
            var first = pipeline.DisposeAsync().AsTask();
            var second = pipeline.DisposeAsync().AsTask();
            foreach (var task in work)
            {
                try { _ = await task.ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                catch (ObjectDisposedException e)
                {
                    Require(e.ObjectName is null || e.ObjectName.Contains("ThumbnailPipeline", StringComparison.Ordinal),
                        "Semaphore disposed while admission was in progress.");
                }
            }
            await Task.WhenAll(first, second).ConfigureAwait(false);
            Require(first.IsCompletedSuccessfully && second.IsCompletedSuccessfully &&
                pipeline.QueueSnapshot.ActiveWorkers == 0, "Concurrent dispose did not drain.");
        }
        Console.WriteLine("[queue-race-dispose] memory/persistent concurrent dispose, cancellation and pressure PASS");
    }

    private static async Task AssertDrainAsync(ThumbnailPipeline pipeline)
    {
        var start = Stopwatch.GetTimestamp();
        while (pipeline.QueueSnapshot.ActiveWorkers > 0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds < 1000)
            await Task.Delay(1).ConfigureAwait(false);
        var q = pipeline.QueueSnapshot;
        Require(q.ActiveWorkers == 0 && q.BackgroundQueued == 0 && q.ForegroundQueued == 0 && q.InteractiveQueued == 0, "Work or permits remained stranded.");
    }

    private static string Hash(ThumbnailResult result) => Convert.ToHexStringLower(
        SHA256.HashData(result.EncodedBytes ?? File.ReadAllBytes(result.CachePath)));
}
