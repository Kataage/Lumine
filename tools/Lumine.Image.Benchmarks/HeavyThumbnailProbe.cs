using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Image;
using NetVips;

internal static class HeavyThumbnailProbe
{
    private const int Count = 16;
    private const int Width = 2400;
    private const int Height = 2800;

    public static void Prepare(string root)
    {
        VipsRuntimePolicy.EnsureConfigured();
        Directory.CreateDirectory(root);
        if (Directory.EnumerateFileSystemEntries(root).Any())
            throw new InvalidOperationException("Fixture directory must be empty.");

        for (var index = 0; index < Count; index++)
        {
            var pixels = new byte[Width * Height * 3];
            new Random(1000 + index).NextBytes(pixels);
            using var memory = NetVips.Image.NewFromMemory<byte>(
                pixels, Width, Height, 3, Enums.BandFormat.Uchar);
            using var image = memory.Copy(interpretation: Enums.Interpretation.Srgb);
            var path = FixturePath(root, index);
            image.Pngsave(path);
            WriteInput(index, path);
        }
    }

    public static async Task RunAsync(string root)
    {
        var sources = new ThumbnailSource[Count];
        for (var index = 0; index < Count; index++)
        {
            var file = new FileInfo(FixturePath(root, index));
            if (file.Length < 19_000_000 || file.Length > 24_000_000)
                throw new InvalidOperationException("Unexpected heavy fixture size.");
            sources[index] = new ThumbnailSource(index + 1, 1, file.FullName,
                file.Length, file.LastWriteTimeUtc.Ticks);
        }

        var cacheRoot = Path.Combine(Path.GetTempPath(), "lumine-heavy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var cache = new ThumbnailCache(cacheRoot);
            await using var pipeline = new ThumbnailPipeline(cache, new ThumbnailPipelineOptions
            {
                WorkerCount = ThumbnailPipelineOptions.DefaultWorkerCount,
                QueueCapacity = 64,
                StorageMode = ThumbnailStorageMode.MemoryOnly,
                EncodedMemoryByteLimit = 256L * 1024 * 1024
            });
            var cold = new ThumbnailResult[Count];
            var time = new double[Count];
            var coldStart = Stopwatch.GetTimestamp();
            cold[0] = await pipeline.RequestAsync(sources[0], ThumbnailProfiles.GridSmall,
                ThumbnailPriority.Foreground);
            time[0] = Stopwatch.GetElapsedTime(coldStart).TotalMilliseconds;
            var batchStart = Stopwatch.GetTimestamp();

            async Task GenerateAsync(int index)
            {
                cold[index] = await pipeline.RequestAsync(sources[index], ThumbnailProfiles.GridSmall,
                    index < 5 ? ThumbnailPriority.Foreground : ThumbnailPriority.Background);
                time[index] = Stopwatch.GetElapsedTime(batchStart).TotalMilliseconds;
            }
            await Task.WhenAll(Enumerable.Range(1, Count - 1).Select(GenerateAsync));
            var batchMs = Stopwatch.GetElapsedTime(batchStart).TotalMilliseconds;

            for (var index = 0; index < Count; index++)
            {
                var result = cold[index];
                if (result.CacheHit || result.SourceMetadata is not { } metadata
                    || result.EncodedBytes is not { Length: > 0 } encoded
                    || metadata.Width != Width || metadata.Height != Height)
                    throw new InvalidOperationException("Cold result did not decode the expected source.");
                if (result.WorkTimings is not { } phases)
                    throw new InvalidOperationException("Cold thumbnail work timings missing.");
                Console.WriteLine(FormattableString.Invariant(
                    $"[heavy-phase] index={index} admission_ms={phases.QueueAdmissionMilliseconds:F3} worker_queue_ms={phases.WorkerQueueMilliseconds:F3} metadata_ms={phases.SourceMetadataMilliseconds:F3} key_wait_ms={phases.SourceKeyWaitMilliseconds:F3} native_setup_ms={phases.NativeSetupMilliseconds:F3} render_encode_ms={phases.RenderEncodeMilliseconds:F3}"));
                var warmStart = Stopwatch.GetTimestamp();
                var hit = await pipeline.RequestAsync(sources[index].WithMetadata(metadata),
                    ThumbnailProfiles.GridSmall, ThumbnailPriority.Foreground);
                var warmMs = Stopwatch.GetElapsedTime(warmStart).TotalMilliseconds;
                if (!hit.CacheHit || hit.EncodedBytes is not { } hitBytes
                    || !encoded.AsSpan().SequenceEqual(hitBytes))
                    throw new InvalidOperationException("Cold/warm thumbnail evidence differs.");
                using var decoded = NetVips.Image.NewFromBuffer(encoded, "");
                if (Math.Max(decoded.Width, decoded.Height) != 256)
                    throw new InvalidOperationException("Thumbnail dimensions changed.");
                var digest = Convert.ToHexString(SHA256.HashData(decoded.WriteToMemory<byte>()));
                Console.WriteLine(FormattableString.Invariant(
                    $"[heavy-thumbnail] index={index} priority={(index < 5 ? "foreground" : "background")} cold_ms={time[index]:F3} warm_ms={warmMs:F3} width={decoded.Width} height={decoded.Height} bands={decoded.Bands} digest={digest}"));
            }

            var stats = pipeline.MemoryCacheStats;
            var disk = await cache.GetStatsAsync();
            if (stats.EntryCount != Count || stats.HitCount < Count || disk.FileCount != 0
                || stats.EncodedBytes > stats.ByteLimit)
                throw new InvalidOperationException("Memory-only cache contract failed.");
            using var process = Process.GetCurrentProcess();
            var diagnostics = pipeline.Diagnostics;
            Console.WriteLine(FormattableString.Invariant(
                $"[heavy-summary] count={Count} batch_ms={batchMs:F3} single_ms={time[0]:F3} foreground_last_ms={time.AsSpan(1, 4).ToArray().Max():F3} entries={stats.EntryCount} encoded_bytes={stats.EncodedBytes} peak_ws={process.PeakWorkingSet64} vips_highwater={NetVips.Stats.MemHighwater} source_opens={diagnostics.SourceOpens} generated={diagnostics.Generated} workers={pipeline.WorkerCount} queue={pipeline.QueueCapacity}"));
        }
        finally
        {
            if (Directory.Exists(cacheRoot)) Directory.Delete(cacheRoot, recursive: true);
        }

        // Hash after timed loading to avoid a diagnostic full read before each trial.
        for (var index = 0; index < Count; index++) WriteInput(index, FixturePath(root, index));
    }

    private static string FixturePath(string root, int index) =>
        Path.Combine(root, index.ToString("D2", CultureInfo.InvariantCulture) + ".png");

    private static void WriteInput(int index, string path)
    {
        using var stream = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(stream));
        Console.WriteLine(FormattableString.Invariant(
            $"[heavy-input] index={index} bytes={stream.Length} digest={hash}"));
    }
}
