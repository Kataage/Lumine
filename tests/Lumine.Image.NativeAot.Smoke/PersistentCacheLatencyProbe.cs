using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class PersistentCacheLatencyProbe
{
    private const int Count = 16;

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        Directory.CreateDirectory(root);
        Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Fixture root must be empty.");
        var fixtures = new ThumbnailSource[Count];
        var known = new ThumbnailSource[Count];
        for (var i = 0; i < Count; i++)
        {
            var path = Path.Combine(root, $"source-{i:D2}.png");
            var bytes = new byte[2400 * 2800 * 3];
            new Random(501 + i).NextBytes(bytes);
            using (var raw = NetVips.Image.NewFromMemory<byte>(bytes, 2400, 2800, 3, Enums.BandFormat.Uchar))
            using (var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
                rgb.Pngsave(path, compression: 0, keep: Enums.ForeignKeep.None);
            var info = new FileInfo(path);
            Require(info.Length is > 19_000_000 and < 22_000_000, "Incorrect source bytes.");
            fixtures[i] = new ThumbnailSource(i + 1, 1, path, info.Length, info.LastWriteTimeUtc.Ticks);
            using var snapshot = ImageSourceSnapshot.Open(path, info.Length, info.LastWriteTimeUtc.Ticks, null, CancellationToken.None);
            known[i] = fixtures[i].WithMetadata(snapshot.Metadata);
        }

        var expected = new string[Count];
        var persistentRoot = Path.Combine(root, "persistent");
        await using (var prime = Create(persistentRoot, ThumbnailStorageMode.PersistentDisk))
        {
            var samples = await BatchAsync(prime, known, "persistent-first", expectHit: false).ConfigureAwait(false);
            for (var i = 0; i < Count; i++)
                expected[i] = Hash(samples[i]);
        }
        await using (var fresh = Create(persistentRoot, ThumbnailStorageMode.PersistentDisk))
        {
            var samples = await BatchAsync(fresh, known, "persistent-restart-known", expectHit: true).ConfigureAwait(false);
            Require(fresh.Diagnostics.SourceOpens == 0 && fresh.Diagnostics.MetadataProbes == 0, "Known restart reopened source.");
            Verify(samples, expected);
        }
        await using (var fresh = Create(persistentRoot, ThumbnailStorageMode.PersistentDisk))
        {
            var samples = await BatchAsync(fresh, fixtures, "persistent-restart-unknown", expectHit: true).ConfigureAwait(false);
            Require(fresh.Diagnostics.SourceOpens == 0 && fresh.Diagnostics.MetadataProbes == Count, "Unknown restart source accounting differs.");
            Verify(samples, expected);
        }
        await using (var memory = Create(Path.Combine(root, "memory"), ThumbnailStorageMode.MemoryOnly))
        {
            var samples = await BatchAsync(memory, known, "memory-first", expectHit: false).ConfigureAwait(false);
            Verify(samples, expected);
            samples = await BatchAsync(memory, known, "memory-resident", expectHit: true).ConfigureAwait(false);
            Require(memory.Diagnostics.SourceOpens == Count, "Resident cache reopened sources.");
            Verify(samples, expected);
        }

        // Actual foreground queue control. Target is a genuine on-disk cache
        // hit; cold foreground requests are deliberately older, not background.
        // This is a structural latency witness, not a claim of unfairness.
        var trial = 0;
        foreach (var loaded in new[] { false, true, true, false })
        {
            var path = Path.Combine(root, "target-" + (++trial).ToString(CultureInfo.InvariantCulture));
            await using (var prime = Create(path, ThumbnailStorageMode.PersistentDisk))
            {
                var target = await prime.RequestAsync(known[^1], ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                Require(!target.CacheHit && Hash(target) == expected[^1], "Target prime mismatch.");
            }
            await using var pipeline = Create(path, ThumbnailStorageMode.PersistentDisk);
            var older = loaded ? known.Take(12).Select(s => pipeline.RequestAsync(s, ThumbnailProfiles.GridSmall)).ToArray() : [];
            var queued = pipeline.QueueSnapshot;
            if (loaded)
            {
                Require(queued.ForegroundQueued >= 6, "Cold foreground backlog did not form.");
            }
            var start = Stopwatch.GetTimestamp();
            var hit = await pipeline.RequestAsync(known[^1], ThumbnailProfiles.GridSmall).ConfigureAwait(false);
            var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(hit.CacheHit && Hash(hit) == expected[^1], "Exact target disk hit changed.");
            var all = await Task.WhenAll(older).ConfigureAwait(false);
            for (var i = 0; i < all.Length; i++) Require(!all[i].CacheHit && Hash(all[i]) == expected[i], "Cold older thumbnail changed.");
            Require(pipeline.Diagnostics.SourceOpens == older.Length, "Target caused a source open.");
            Console.WriteLine(FormattableString.Invariant($"[persistent-target] trial={trial} backlog={loaded} foreground_queued={queued.ForegroundQueued} active={queued.ActiveWorkers} target_ms={ms:F3} cold_older={older.Length} source_opens={pipeline.Diagnostics.SourceOpens} exact=PASS"));
        }
        Console.WriteLine("[persistent-cache-latency] exact encoded parity, cold and restart accounting PASS");
    }

    private static ThumbnailPipeline Create(string root, ThumbnailStorageMode mode) =>
        new(new ThumbnailCache(root), new ThumbnailPipelineOptions
        {
            WorkerCount = 2,
            QueueCapacity = 256,
            StorageMode = mode
        });

    private static async Task<ThumbnailResult[]> BatchAsync(ThumbnailPipeline pipeline, ThumbnailSource[] source, string label, bool expectHit)
    {
        var latencies = new double[source.Length];
        var before = GC.GetTotalAllocatedBytes(true);
        var batchStart = Stopwatch.GetTimestamp();
        var tasks = source.Select(async (item, index) =>
        {
            var start = Stopwatch.GetTimestamp();
            var result = await pipeline.RequestAsync(item, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
            latencies[index] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Require(result.CacheHit == expectHit && result.Width == 219 && result.Height == 256, "Unexpected cache hit or geometry.");
            return result;
        }).ToArray();
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var total = Stopwatch.GetElapsedTime(batchStart).TotalMilliseconds;
        var allocated = GC.GetTotalAllocatedBytes(true) - before;
        Array.Sort(latencies);
        Console.WriteLine(FormattableString.Invariant($"[persistent-batch] phase={label} count={results.Length} elapsed_ms={total:F3} median_ms={latencies[latencies.Length/2]:F3} max_ms={latencies[^1]:F3} allocated={allocated} source_opens={pipeline.Diagnostics.SourceOpens} metadata_probes={pipeline.Diagnostics.MetadataProbes}"));
        return results;
    }

    private static string Hash(ThumbnailResult result) => Convert.ToHexStringLower(
        SHA256.HashData(result.EncodedBytes ?? File.ReadAllBytes(result.CachePath)));

    private static void Verify(ThumbnailResult[] results, string[] expected)
    {
        Require(results.Length == expected.Length, "Count changed.");
        for (var i = 0; i < results.Length; i++)
            Require(Hash(results[i]) == expected[i], "Cache storage output digest changed.");
    }
}
