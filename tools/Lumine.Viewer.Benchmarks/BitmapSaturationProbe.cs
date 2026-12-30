using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Avalonia.Headless;
using Lumine.Core;
using Lumine.Image;
using Lumine.Viewer;
using NetVips;

namespace Lumine.Viewer.Benchmarks;

// Real 20 MB synthetic sources are encoded via the production thumbnail
// pipeline once, then the exact same WebP bytes feed actual Skia bitmaps
// for unique cache identities. This is not physical monitor timing.
internal static class BitmapSaturationProbe
{
    private const int Sources = 16;
    private const int Pins = 28;
    private const int Misses = 3000;
    private const int Width = 2400;
    private const int Height = 2800;

    public static async Task RunAsync(string root, string mode)
    {
        if (mode == "prepare")
        {
            VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
            Directory.CreateDirectory(root);
            Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Synthetic root must be empty.");
            await using var pipeline = new ThumbnailPipeline(
                new ThumbnailCache(Path.Combine(root, "cache"), CoreResourcePolicy.Default),
                ThumbnailPipelineOptions.FromResourcePolicy(CoreResourcePolicy.Default, ThumbnailStorageMode.MemoryOnly));
            for (var index = 0; index < Sources; index++)
            {
                var path = SourcePath(root, index);
                var pixels = new byte[Width * Height * 3];
                new Random(10000 + index).NextBytes(pixels);
                using (var memory = NetVips.Image.NewFromMemory<byte>(pixels, Width, Height, 3,
                           Enums.BandFormat.Uchar))
                using (var image = memory.Copy(interpretation: Enums.Interpretation.Srgb))
                {
                    image.Pngsave(path);
                }

                var info = new FileInfo(path);
                Require(info.Length is >= 19_000_000 and <= 24_000_000, "Unexpected source bytes.");
                var source = new ThumbnailSource(index + 1, 1, path, info.Length, info.LastWriteTimeUtc.Ticks);
                var result = await pipeline.RequestAsync(source, ThumbnailProfiles.GridSmall);
                Require(result.EncodedBytes is { Length: > 0 } && result.Height == 256,
                    "Actual product WebP generation failed.");
                await File.WriteAllBytesAsync(TilePath(root, index), result.EncodedBytes!);
            }
            await WriteDigestsAsync(root);
            return;
        }
        if (mode == "regenerate")
        {
            var paths = Enumerable.Range(0, Sources).Select(index => SourcePath(root, index)).ToArray();
            var sources = paths.Select((path, index) =>
            {
                var info = new FileInfo(path);
                return new ThumbnailSource(index + 1, 1, path, info.Length, info.LastWriteTimeUtc.Ticks);
            }).ToArray();
            var expected = new byte[Sources][];
            for (var index = 0; index < Sources; index++)
            {
                expected[index] = await File.ReadAllBytesAsync(TilePath(root, index));
            }
            foreach (var knownMetadata in new[] { false, true })
            {
                await using var pipeline = new ThumbnailPipeline(
                    new ThumbnailCache(Path.Combine(root, "cold-probe-cache"), CoreResourcePolicy.Default),
                    ThumbnailPipelineOptions.FromResourcePolicy(CoreResourcePolicy.Default, ThumbnailStorageMode.MemoryOnly));
                var measured = new double[Sources];
                var before = GC.GetTotalAllocatedBytes(true);
                for (var index = 0; index < Sources; index++)
                {
                    var started = Stopwatch.GetTimestamp();
                    var result = await pipeline.RequestAsync(sources[index], ThumbnailProfiles.GridSmall);
                    measured[index] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    Require(!result.CacheHit && result.Width == 219 && result.Height == 256
                        && result.EncodedBytes is not null && result.EncodedBytes.AsSpan().SequenceEqual(expected[index])
                        && result.SourceMetadata is not null, "Actual cold thumbnail key/output changed.");
                    sources[index] = sources[index].WithMetadata(result.SourceMetadata!);
                }
                Require(pipeline.Diagnostics.SourceOpens == Sources && pipeline.Diagnostics.Generated == Sources
                    && pipeline.MemoryCacheStats.EntryCount == Sources, "Cold request work or bounded cache changed.");
                var allocated = GC.GetTotalAllocatedBytes(true) - before;
                Array.Sort(measured);
                Console.WriteLine(FormattableString.Invariant(
                    $"[key-cold-real] known={knownMetadata} sources={Sources} total_ms={measured.Sum():F3} median_ms={(measured[7]+measured[8])/2:F3} max_ms={measured[^1]:F3} allocated={allocated} exact_encoded=PASS"));
            }
            return;
        }
        if (mode == "verify")
        {
            await WriteDigestsAsync(root);
            return;
        }
        if (mode != "probe") throw new ArgumentException("Unknown saturation mode.");

        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        var thumbnails = new (byte[] Bytes, int Width, int Height)[Sources];
        for (var index = 0; index < Sources; index++)
        {
            var encoded = await File.ReadAllBytesAsync(TilePath(root, index));
            using var thumbnail = NetVips.Image.NewFromBuffer(encoded, "");
            thumbnails[index] = (encoded, thumbnail.Width, thumbnail.Height);
        }

        await using var headless = HeadlessUnitTestSession.StartNew(typeof(BenchmarkApplication));
        await headless.Dispatch(async () =>
        {
            await ProbeAsync(thumbnails, 64, 32L * 1024 * 1024);
            await ProbeAsync(thumbnails, 2048, CoreResourcePolicy.Default.DecodedThumbnailByteLimit);
            return 0;
        }, CancellationToken.None);
    }

    private static async Task ProbeAsync((byte[] Bytes, int Width, int Height)[] thumbnails,
        int entries, long byteLimit)
    {
        await using var cache = new DecodedBitmapCache(entries, byteLimit, maxThumbnailDimension: 384);
        ViewerThumbnail Thumb(int index)
        {
            var tile = thumbnails[index % thumbnails.Length];
            return new ViewerThumbnail(index.ToString(CultureInfo.InvariantCulture), string.Empty,
                tile.Width, tile.Height, EncodedBytes: tile.Bytes);
        }

        var pinned = new List<DecodedBitmapLease>(Pins);
        try
        {
            for (var index = 0; index < entries; index++)
            {
                var lease = await cache.AcquireAsync(Thumb(index));
                if (index < Pins) pinned.Add(lease);
                else lease.Dispose();
            }
            Require(cache.Diagnostics.EntryCount == entries && cache.Diagnostics.EstimatedBytes <= byteLimit,
                "Cache was not saturated at the selected existing capacity.");
            var latencies = new double[Misses];
            var allocated = GC.GetTotalAllocatedBytes(true);
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < Misses; i++)
            {
                var tileStart = Stopwatch.GetTimestamp();
                using var lease = await cache.AcquireAsync(Thumb(entries + i));
                latencies[i] = Stopwatch.GetElapsedTime(tileStart).TotalMilliseconds;
                var expected = thumbnails[(entries + i) % thumbnails.Length];
                Require(lease.Bitmap.PixelSize.Width == expected.Width
                    && lease.Bitmap.PixelSize.Height == expected.Height,
                    "Presentation dimensions differ.");
            }
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var allocatedBytes = GC.GetTotalAllocatedBytes(true) - allocated;
            Array.Sort(latencies);
            Require(cache.Diagnostics.EntryCount == entries && cache.Diagnostics.EstimatedBytes <= byteLimit
                && pinned.All(static x => x.Bitmap.PixelSize.Height == 256),
                "Cache bound or live pinned bitmap changed.");
            Require(!cache.TryAcquireExisting(Thumb(Pins), out _),
                "Oldest unleased bitmap was not evicted.");
            Require(cache.TryAcquireExisting(Thumb(entries + Misses - 1), out var latest)
                && latest is not null, "Newest bitmap is not resident.");
            latest!.Dispose();
            using var process = Process.GetCurrentProcess();
            Console.WriteLine(FormattableString.Invariant(
                $"[bitmap-saturation] capacity={entries} pins={Pins} unique_misses={Misses} elapsed_ms={elapsed:F3} p95_ms={latencies[2849]:F3} allocated={allocatedBytes} peak_ws={process.PeakWorkingSet64} entries={cache.Diagnostics.EntryCount} bytes={cache.Diagnostics.EstimatedBytes}"));
        }
        finally
        {
            foreach (var lease in pinned) lease.Dispose();
        }
    }

    private static async Task WriteDigestsAsync(string root)
    {
        for (var index = 0; index < Sources; index++)
        {
            await using var source = File.OpenRead(SourcePath(root, index));
            await using var tile = File.OpenRead(TilePath(root, index));
            Console.WriteLine(FormattableString.Invariant(
                $"[bitmap-saturation-input] index={index} source_bytes={source.Length} source={Convert.ToHexString(await SHA256.HashDataAsync(source))} tile_bytes={tile.Length} tile={Convert.ToHexString(await SHA256.HashDataAsync(tile))}"));
        }
    }

    private static string SourcePath(string root, int index) =>
        Path.Combine(root, $"source-{index:D2}.png");
    private static string TilePath(string root, int index) =>
        Path.Combine(root, $"tile-{index:D2}.webp");

    private static void Require(bool ok, string failure)
    {
        if (!ok) throw new InvalidOperationException(failure);
    }
}
