using System.Diagnostics;
using Lumine.Core;
using Lumine.Image;
using NetVips;
using System.Security.Cryptography;

internal static class AdmissionDisposeProbe
{
    internal static async Task RunAsync(string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "source.png");
        if (!File.Exists(path))
        {
            var data = new byte[2400 * 2800 * 3];
            new Random(725).NextBytes(data);
            using var raw = NetVips.Image.NewFromMemory<byte>(data, 2400, 2800, 3, Enums.BandFormat.Uchar);
            using var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
            rgb.Pngsave(path, compression: 0, keep: Enums.ForeignKeep.None);
        }
        var info = new FileInfo(path);
        using var snapshot = await ImageSourceSnapshot.OpenAsync(path, info.Length, info.LastWriteTimeUtc.Ticks).ConfigureAwait(false);
        var source = new ThumbnailSource(1, 1, path, info.Length, info.LastWriteTimeUtc.Ticks).WithMetadata(snapshot.Metadata);
        string expected;
        await using (var prime = new ThumbnailPipeline(new ThumbnailCache(Path.Combine(root, "prime")),
            new ThumbnailPipelineOptions { WorkerCount = 1, StorageMode = ThumbnailStorageMode.MemoryOnly }))
        {
            var tile = await prime.RequestAsync(source, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
            expected = Hash(tile);
            for (var i = 0; i < 10000; i++)
            {
                var hit = await prime.RequestAsync(source, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                if (!hit.CacheHit || !ReferenceEquals(tile.EncodedBytes, hit.EncodedBytes)) throw new InvalidOperationException("Warm hit changed.");
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var warmStart = Stopwatch.GetTimestamp();
            for (var i = 0; i < 100000; i++)
            {
                var request = prime.RequestAsync(source, ThumbnailProfiles.GridSmall);
                if (!request.IsCompletedSuccessfully) throw new InvalidOperationException("Warm hit entered admission.");
                var hit = await request.ConfigureAwait(false);
                if (!hit.CacheHit || !ReferenceEquals(tile.EncodedBytes, hit.EncodedBytes)) throw new InvalidOperationException("Warm hit changed.");
            }
            var warmMs = Stopwatch.GetElapsedTime(warmStart).TotalMilliseconds;
            Console.WriteLine(FormattableString.Invariant($"[admission-warm] count=100000 elapsed_ms={warmMs:F3} allocated={GC.GetAllocatedBytesForCurrentThread()-allocated} source_opens={prime.Diagnostics.SourceOpens}"));
        }
        var cacheRoot = Path.Combine(root, "run-" + Guid.NewGuid().ToString("N"));
        foreach (var mode in new[] { ThumbnailStorageMode.MemoryOnly, ThumbnailStorageMode.PersistentDisk })
        foreach (var workers in new[] { 1, 4 })
        {
            var expectedDisposed = 0;
            var unexpectedDisposed = 0;
            var completed = 0;
            var cancelled = 0;
            var drained = 0;
            var start = Stopwatch.GetTimestamp();
            for (var trial = 0; trial < 64; trial++)
            {
                var pipeline = new ThumbnailPipeline(new ThumbnailCache(Path.Combine(cacheRoot, $"{mode}-{workers}-{trial}")),
                    new ThumbnailPipelineOptions { WorkerCount = workers, QueueCapacity = 4, InteractiveQueueCapacity = 4, StorageMode = mode });
                using var cancel = new CancellationTokenSource();
                var requests = Enumerable.Range(0, 18).Select(i => pipeline.RequestAsync(source with { AssetId = i + 1 },
                    ThumbnailProfiles.GridSmall, i % 4 == 0 ? ThumbnailPriority.Interactive
                        : i % 2 == 0 ? ThumbnailPriority.Background : ThumbnailPriority.Foreground,
                    i % 3 == 0 ? cancel.Token : CancellationToken.None)).ToList();
                cancel.Cancel();
                requests.Add(pipeline.RequestAsync(source with { AssetId = 100 }, ThumbnailProfiles.GridSmall));
                var first = pipeline.DisposeAsync().AsTask();
                var second = pipeline.DisposeAsync().AsTask();
                foreach (var task in requests)
                {
                    try
                    {
                        var tile = await task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        if (Hash(tile) != expected) throw new InvalidOperationException("Completed output changed.");
                        completed++;
                    }
                    catch (OperationCanceledException) { cancelled++; }
                    catch (ObjectDisposedException e)
                    {
                        if (e.ObjectName?.Contains("ThumbnailPipeline", StringComparison.Ordinal) == true)
                        {
                            expectedDisposed++;
                        }
                        else
                        {
                            unexpectedDisposed++;
                            Console.WriteLine($"[admission-dispose-unexpected] mode={mode} workers={workers} trial={trial} object={e.ObjectName ?? "<null>"} stack={e.StackTrace}");
                        }
                    }
                }
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (pipeline.QueueSnapshot.ActiveWorkers != 0 || pipeline.QueueSnapshot.ForegroundQueued != 0
                    || pipeline.QueueSnapshot.BackgroundQueued != 0 || pipeline.QueueSnapshot.InteractiveQueued != 0)
                    throw new InvalidOperationException("Pipeline failed to drain.");
                drained++;
            }
            Console.WriteLine(FormattableString.Invariant($"[admission-dispose-summary] mode={mode} workers={workers} trials=64 completed={completed} cancelled={cancelled} expectedDisposed={expectedDisposed} unexpectedDisposed={unexpectedDisposed} drained={drained} elapsed_ms={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3}"));
        }
        Console.WriteLine("[admission-dispose-probe] completed exact output and bounded teardown observation");
    }

    private static string Hash(ThumbnailResult tile) => Convert.ToHexStringLower(
        SHA256.HashData(tile.EncodedBytes ?? File.ReadAllBytes(tile.CachePath)));
}
