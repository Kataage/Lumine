using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Image;
using NetVips;

internal static class ThumbnailKeyCacheProbe
{
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    // Frozen v4 formula from the baseline revision.
    private static string Legacy(ThumbnailSource source, ThumbnailProfile profile)
    {
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"4|{source.AssetId}|{source.SourceRevision}|{source.FileSize}|{source.ModifiedAtUtcTicks}|{source.SourceIdentity ?? "-"}|{profile.Id}|{profile.Version}|{profile.MaxWidth}|{profile.MaxHeight}|{profile.Quality}|linear={profile.LinearLight}");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    internal static async Task RunAsync()
    {
        var source = new ThumbnailSource(7, 1, "synthetic.png", 20160240, 638000000000000000);
        string?[] identities = [null, "", "ntfs-usn:0123456789abcdef:fedcba9876543210",
            "win-fileid-v1:" + new string('a', 64), "sha256:" + new string('b', 64),
            "日本語-é-😀", "\ud800", new string('c', 510), new string('絵', 512), new string('x', 4096)];
        string[] names = ["grid-small", "日本語-😀", "\udc00", new string('a', 512), new string('絵', 1000)];
        var parityCount = 0;
        foreach (var culture in new[] { "ja-JP", "tr-TR", "ar-SA" })
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            foreach (var identity in identities)
            foreach (var name in names)
            foreach (var linear in new[] { false, true })
            {
                var input = source with
                {
                    AssetId = long.MaxValue,
                    SourceRevision = long.MaxValue,
                    FileSize = long.MaxValue,
                    ModifiedAtUtcTicks = long.MinValue,
                    SourceIdentity = identity
                };
                var profile = new ThumbnailProfile(name, int.MaxValue, 1, 100, int.MaxValue, linear);
                Require(ThumbnailCache.GetCacheKey(input, profile) == Legacy(input, profile), "Canonical key parity failed.");
                parityCount++;
            }
        }
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"[key-parity] {parityCount} legacy comparisons PASS");

        var inputs = Enumerable.Range(0, 1024).Select(i => source with
        {
            AssetId = i + 1,
            SourceIdentity = identities[2 + i % 3]
        }).ToArray();
        var expected = inputs.Select(input => Legacy(input, ThumbnailProfiles.GridSmall)).ToArray();
        for (var i = 0; i < 20000; i++)
        {
            Require(ThumbnailCache.GetCacheKey(inputs[i % inputs.Length], ThumbnailProfiles.GridSmall)
                == expected[i % inputs.Length], "Warm-up digest mismatch.");
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        var start = Stopwatch.GetTimestamp();
        const int keyIterations = 250000;
        for (var i = 0; i < keyIterations; i++)
        {
            var index = i % inputs.Length;
            Require(ThumbnailCache.GetCacheKey(inputs[index], ThumbnailProfiles.GridSmall) == expected[index], "Key mismatch.");
        }
        var keyMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var keyAllocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine(FormattableString.Invariant($"[key-benchmark] iterations={keyIterations} elapsed_ms={keyMs:F3} allocated={keyAllocated}"));

        var root = Path.Combine(Path.GetTempPath(), "lumine-key-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var cache = new ThumbnailCache(Path.Combine(root, "cache"));
            var path = Path.Combine(root, "noise.png");
            var pixels = new byte[2400 * 2800 * 3];
            new Random(37).NextBytes(pixels);
            using (var raw = NetVips.Image.NewFromMemory<byte>(pixels, 2400, 2800, 3, Enums.BandFormat.Uchar))
            using (var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
            {
                rgb.Pngsave(path, compression: 0, keep: Enums.ForeignKeep.None);
            }
            var file = new FileInfo(path);
            Require(file.Length is > 19_000_000 and < 22_000_000, "Unexpected fixture file size.");
            await using var pipeline = new ThumbnailPipeline(cache, new ThumbnailPipelineOptions
            {
                WorkerCount = 1,
                QueueCapacity = 8,
                StorageMode = ThumbnailStorageMode.MemoryOnly,
                EncodedMemoryByteLimit = 16L * 1024 * 1024
            });
            var coldSource = new ThumbnailSource(1, 1, path, file.Length, file.LastWriteTimeUtc.Ticks);
            var cold = await pipeline.RequestAsync(coldSource, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
            Require(!cold.CacheHit && cold.SourceMetadata is not null && cold.EncodedBytes is { Length: > 0 }, "Cold request failed.");
            var prepared = coldSource.WithMetadata(cold.SourceMetadata!);
            Require(cold.CacheKey == Legacy(prepared, ThumbnailProfiles.GridSmall), "Cold key changed.");
            var encoded = cold.EncodedBytes!;
            var hash = Convert.ToHexStringLower(SHA256.HashData(encoded));
            Console.WriteLine($"[key-real] source_bytes={file.Length} encoded_bytes={encoded.Length} digest={hash} dimensions={cold.Width}x{cold.Height}");
            foreach (var remembered in new[] { false, true })
            {
                var request = remembered ? coldSource : prepared;
                var expectedMetadata = remembered ? cold.SourceMetadata : prepared.PersistedMetadata;
                const int iterations = 100000;
                for (var i = 0; i < 20000; i++)
                {
                    var warm = await pipeline.RequestAsync(request, ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                    Require(warm.CacheHit && ReferenceEquals(encoded, warm.EncodedBytes), "Warm-up hit failed.");
                }
                before = GC.GetAllocatedBytesForCurrentThread();
                start = Stopwatch.GetTimestamp();
                for (var i = 0; i < iterations; i++)
                {
                    var task = pipeline.RequestAsync(request, ThumbnailProfiles.GridSmall);
                    Require(task.IsCompletedSuccessfully, "Warm key hit unexpectedly queued work.");
                    var warm = await task.ConfigureAwait(false);
                    Require(warm.CacheHit && ReferenceEquals(encoded, warm.EncodedBytes)
                        && warm.CacheKey == cold.CacheKey && Equals(warm.SourceMetadata, expectedMetadata),
                        "Warm key/metadata/encoded identity changed.");
                }
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var allocation = GC.GetAllocatedBytesForCurrentThread() - before;
                Console.WriteLine(FormattableString.Invariant($"[key-real-hit] remembered={remembered} iterations={iterations} elapsed_ms={elapsed:F3} allocated={allocation}"));
            }
            Require(pipeline.Diagnostics.SourceOpens == 1 && pipeline.Diagnostics.Generated == 1
                && pipeline.MemoryCacheStats.EntryCount == 1 && pipeline.MemoryCacheStats.EncodedBytes == encoded.LongLength,
                "Warm cache incurred generation or changed retained bytes.");
            Console.WriteLine("[key-real-hit] exact digest, bounded memory and no source reopens PASS");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
