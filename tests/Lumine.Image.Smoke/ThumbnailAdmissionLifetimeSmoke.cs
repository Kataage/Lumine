using System.Diagnostics;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class ThumbnailAdmissionLifetimeSmoke
{
    private static readonly ThumbnailStorageMode[] Modes =
        [ThumbnailStorageMode.MemoryOnly, ThumbnailStorageMode.PersistentDisk];
    private static readonly int[] WorkerCounts = [1, 4];
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    internal static async Task RunAsync(string parent)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        var root = Path.Combine(parent, "admission-lifetime");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "source.png");
        var data = new byte[2400 * 2800 * 3];
        new Random(725).NextBytes(data);
        using (var raw = NetVips.Image.NewFromMemory<byte>(data, 2400, 2800, 3, Enums.BandFormat.Uchar))
        using (var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
        {
            rgb.Pngsave(path, compression: 0, keep: Enums.ForeignKeep.None);
        }

        var info = new FileInfo(path);
        string originalDigest;
        // Digest the actual file, not the uncompressed fixture bytes.
        using (var stream = File.OpenRead(path))
        {
            originalDigest = Convert.ToHexString(SHA256.HashData(stream));
        }
        using var snapshot = await ImageSourceSnapshot.OpenAsync(
            path, info.Length, info.LastWriteTimeUtc.Ticks).ConfigureAwait(false);
        var source = new ThumbnailSource(1, 1, path, info.Length, info.LastWriteTimeUtc.Ticks)
            .WithMetadata(snapshot.Metadata);

        string expected;
        await using (var prime = new ThumbnailPipeline(
            new ThumbnailCache(Path.Combine(root, "prime")),
            new ThumbnailPipelineOptions { WorkerCount = 1, StorageMode = ThumbnailStorageMode.MemoryOnly }))
        {
            var tile = await prime.RequestAsync(source, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
            expected = Hash(tile);
            var request = prime.RequestAsync(source, ThumbnailProfiles.GridSmall);
            if (!request.IsCompletedSuccessfully)
                throw new InvalidOperationException("Resident hit started queue admission.");
            var hit = await request.ConfigureAwait(false);
            if (!hit.CacheHit || !ReferenceEquals(tile.EncodedBytes, hit.EncodedBytes))
                throw new InvalidOperationException("Resident hit identity changed.");
        }

        foreach (var mode in Modes)
        foreach (var workers in WorkerCounts)
        {
            const int immediateTrials = 32;
            const int activeTrials = 8;
            var activeObserved = 0;
            for (var trial = 0; trial < immediateTrials + activeTrials; trial++)
            {
                var pipeline = new ThumbnailPipeline(
                    new ThumbnailCache(Path.Combine(root, $"{mode}-{workers}-{trial}")),
                    new ThumbnailPipelineOptions
                    {
                        WorkerCount = workers, QueueCapacity = 4, InteractiveQueueCapacity = 4,
                        StorageMode = mode
                    });
                using var cancel = new CancellationTokenSource();
                using var promotion = new CancellationTokenSource();
                var requests = new List<Task<ThumbnailResult>>(20);
                for (var i = 0; i < 18; i++)
                {
                    var distinct = source with { AssetId = i + 1 };
                    var token = i % 3 == 0 ? cancel.Token : CancellationToken.None;
                    if (trial >= immediateTrials && i % 4 == 2)
                    {
                        requests.Add(pipeline.RequestPromotableBackgroundAsync(
                            distinct, ThumbnailProfiles.GridSmall, promotion.Token, token));
                    }
                    else
                    {
                        var priority = i % 4 == 0 ? ThumbnailPriority.Interactive
                            : i % 2 == 0 ? ThumbnailPriority.Background : ThumbnailPriority.Foreground;
                        requests.Add(pipeline.RequestAsync(distinct, ThumbnailProfiles.GridSmall, priority, token));
                    }
                }

                if (trial >= immediateTrials)
                {
                    // The large, real image exercises retirement while a worker owns native work.
                    var start = Stopwatch.GetTimestamp();
                    while (!pipeline.SnapshotActiveWork().Any(static item => item.Phase == ThumbnailWorkPhase.NativeEvaluation))
                    {
                        if (Stopwatch.GetElapsedTime(start) >= Timeout)
                            throw new InvalidOperationException("No native evaluation observed before retirement.");
                        await Task.Delay(1).ConfigureAwait(false);
                    }
                    activeObserved++;
                    promotion.Cancel();
                }
                cancel.Cancel();
                requests.Add(pipeline.RequestAsync(source with { AssetId = 100 }, ThumbnailProfiles.GridSmall));
                var first = pipeline.DisposeAsync().AsTask();
                var second = pipeline.DisposeAsync().AsTask();
                // No internal semaphore or CTS disposal exception may escape.
                foreach (var request in requests)
                    await VerifyTerminalAsync(request, expected).ConfigureAwait(false);
                await Task.WhenAll(first, second).WaitAsync(Timeout).ConfigureAwait(false);
                var state = pipeline.QueueSnapshot;
                if (state.ActiveWorkers != 0 || state.ForegroundQueued != 0
                    || state.BackgroundQueued != 0 || state.InteractiveQueued != 0)
                    throw new InvalidOperationException("Disposed pipeline did not drain.");
                try
                {
                    await pipeline.RequestAsync(source, ThumbnailProfiles.GridSmall).WaitAsync(Timeout).ConfigureAwait(false);
                    throw new InvalidOperationException("Disposed pipeline accepted new work.");
                }
                catch (ObjectDisposedException exception) when (
                    exception.ObjectName?.Contains(nameof(ThumbnailPipeline), StringComparison.Ordinal) == true)
                {
                }
            }
            if (activeObserved != activeTrials)
                throw new InvalidOperationException("Active retirement coverage was lost.");
            Console.WriteLine($"[thumbnail-admission-lifetime] PASS {mode}, workers={workers}, immediate={immediateTrials}, nativeActive={activeObserved}");
        }

        using var original = File.OpenRead(path);
        if (!string.Equals(originalDigest, Convert.ToHexString(SHA256.HashData(original)), StringComparison.Ordinal))
            throw new InvalidOperationException("Thumbnail retirement changed the source.");
    }

    private static async Task VerifyTerminalAsync(Task<ThumbnailResult> request, string expected)
    {
        try
        {
            var tile = await request.WaitAsync(Timeout).ConfigureAwait(false);
            if (!string.Equals(Hash(tile), expected, StringComparison.Ordinal))
                throw new InvalidOperationException("Completed thumbnail output changed.");
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException exception) when (
            exception.ObjectName?.Contains(nameof(ThumbnailPipeline), StringComparison.Ordinal) == true)
        {
        }
    }

    private static string Hash(ThumbnailResult tile) =>
        Convert.ToHexString(SHA256.HashData(tile.EncodedBytes ?? File.ReadAllBytes(tile.CachePath)));
}
