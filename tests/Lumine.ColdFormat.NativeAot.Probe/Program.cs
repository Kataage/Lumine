using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Image;
using NetVips;

static void Require(bool value, string message)
{
    if (!value) throw new InvalidOperationException(message);
}

static string Digest(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(stream));
}
static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
static double Ms(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

static void WriteRgb(string root, string name, int w, int h, bool smooth,
    Action<NetVips.Image, string> writer, int noisyRows = 0)
{
    var data = new byte[checked(w * h * 3)];
    if (smooth)
    {
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var off = (y * w + x) * 3;
            data[off] = (byte)((x / 23 + y / 19) % 256);
            data[off + 1] = (byte)((x / 9 + y / 43) % 256);
            data[off + 2] = (byte)((x / 39 + y / 29) % 256);
        }
        if (noisyRows != 0)
            new Random(84304).NextBytes(data.AsSpan(0, checked(w * noisyRows * 3)));
    }
    else new Random(84301).NextBytes(data);
    using var mem = NetVips.Image.NewFromMemory<byte>(data, w, h, 3, Enums.BandFormat.Uchar);
    using var srgb = mem.Copy(interpretation: Enums.Interpretation.Srgb);
    writer(srgb, Path.Combine(root, name));
}

static void Prepare(string root)
{
    Require(!Directory.Exists(root), "Fixture root must be fresh.");
    Directory.CreateDirectory(root);
    WriteRgb(root, "noise-rgb8.png", 2400, 2800, false, (image, path) =>
    {
        image.Pngsave(path, compression: 6, keep: Enums.ForeignKeep.None);
        image.Webpsave(Path.Combine(root, "noise-rgb8.webp"), lossless: true, q: 100, keep: Enums.ForeignKeep.None);
        using var p3 = image.IccTransform("p3", inputProfile: "srgb");
        p3.Pngsave(Path.Combine(root, "noise-rgb8-p3.png"), keep: Enums.ForeignKeep.Icc);
    });
    WriteRgb(root, "gradient-stored.png", 2400, 2800, true, (image, path) =>
    {
        image.Pngsave(path, compression: 0, keep: Enums.ForeignKeep.None);
        image.Pngsave(Path.Combine(root, "gradient-deflate.png"), compression: 6, keep: Enums.ForeignKeep.None);
    });
    WriteRgb(root, "mixed-large-rgb8.png", 3600, 5600, true,
        static (image, path) => image.Pngsave(path, compression: 6, keep: Enums.ForeignKeep.None),
        noisyRows: 1850);
    WriteRgb(root, "noise-baseline.jpg", 2900, 2900, false, (image, path) =>
    {
        image.Jpegsave(path, q: 95, subsampleMode: Enums.ForeignSubsample.Off, interlace: false, keep: Enums.ForeignKeep.None);
        image.Jpegsave(Path.Combine(root, "noise-progressive.jpg"), q: 95, subsampleMode: Enums.ForeignSubsample.Off,
            interlace: true, keep: Enums.ForeignKeep.None);
    });
    var rgba = new byte[checked(2250 * 2250 * 4)];
    new Random(84302).NextBytes(rgba);
    using (var raw = NetVips.Image.NewFromMemory<byte>(rgba, 2250, 2250, 4, Enums.BandFormat.Uchar))
    using (var srgb = raw.Copy(interpretation: Enums.Interpretation.Srgb))
        srgb.Pngsave(Path.Combine(root, "noise-rgba8.png"), compression: 6, keep: Enums.ForeignKeep.None);
    var bytes16 = new byte[checked(1900 * 1800 * 6)];
    new Random(84303).NextBytes(bytes16);
    var words = new ushort[bytes16.Length / 2];
    Buffer.BlockCopy(bytes16, 0, words, 0, bytes16.Length);
    using (var raw = NetVips.Image.NewFromMemory<ushort>(words, 1900, 1800, 3, Enums.BandFormat.Ushort))
    using (var rgb = raw.Copy(interpretation: Enums.Interpretation.Rgb16))
        rgb.Pngsave(Path.Combine(root, "noise-rgb16.png"), compression: 6, bitdepth: 16, keep: Enums.ForeignKeep.None);
    foreach (var path in Directory.EnumerateFiles(root).OrderBy(p => p, StringComparer.Ordinal))
    {
        using var header = NetVips.Image.NewFromFile(path, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        var bytes = new FileInfo(path).Length;
        var bitDepth = header.Format switch { Enums.BandFormat.Uchar => 8, Enums.BandFormat.Ushort => 16, _ => 0 };
        Require(bitDepth > 0, "Unexpected fixture pixel format.");
        var raw = bitDepth == 16
            ? Convert.ToHexStringLower(SHA256.HashData(System.Runtime.InteropServices.MemoryMarshal.AsBytes(header.WriteToMemory<ushort>().AsSpan())))
            : Hash(header.WriteToMemory<byte>());
        Console.WriteLine(FormattableString.Invariant(
            $"[fixture] name={Path.GetFileName(path)} bytes={bytes} w={header.Width} h={header.Height} bands={header.Bands} depth={bitDepth} raw_bytes={(long)header.Width * header.Height * header.Bands * (bitDepth / 8)} alpha={header.HasAlpha()} icc={header.Contains("icc-profile-data")} source_sha={Digest(path)} raster_sha={raw}"));
    }
}

static async Task RunAsync(string root, string name, bool healthy)
{
    Require(Path.GetFileName(name) == name && name.Length < 80, "Fixture name only.");
    var path = Path.Combine(root, name);
    var file = new FileInfo(path);
    Require(file.Exists, "Missing fixture.");
    using var proc = Process.GetCurrentProcess();
    var cacheDir = Path.Combine(Path.GetTempPath(), "lumine-cold-format-" + Guid.NewGuid().ToString("N"));
    try
    {
        var cache = new ThumbnailCache(cacheDir);
        var profile = ThumbnailProfiles.GridSmall;
        var opts = ThumbnailPipelineOptions.FromResourcePolicy(CoreResourcePolicy.Default,
            ThumbnailStorageMode.MemoryOnly, () => 1L, () => healthy);
        Console.WriteLine(FormattableString.Invariant(
            $"[process] fixture={name} healthy={healthy} workers={opts.WorkerCount} vips={NetVips.NetVips.Version(0)}.{NetVips.NetVips.Version(1)}.{NetVips.NetVips.Version(2)} initial_ws={proc.WorkingSet64} initial_peak={proc.PeakWorkingSet64}"));
        await using var pipeline = new ThumbnailPipeline(cache, opts);
        string? referenceBytes = null;
        string? referencePixels = null;
        for (var i = 0; i < 6; i++)
        {
            var source = new ThumbnailSource(i + 1, 1, path, file.Length, file.LastWriteTimeUtc.Ticks);
            var before = pipeline.Diagnostics;
            var allocated = GC.GetTotalAllocatedBytes(precise: true);
            proc.Refresh();
            var beforePeak = proc.PeakWorkingSet64;
            var start = Stopwatch.GetTimestamp();
            var cold = await pipeline.RequestAsync(source, profile, ThumbnailPriority.Foreground).ConfigureAwait(false);
            var coldMs = Ms(start);
            proc.Refresh();
            var coldPeak = proc.PeakWorkingSet64;
            var nativePeak = NetVips.Stats.MemHighwater;
            var deltaAlloc = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            var after = pipeline.Diagnostics;
            Require(!cold.CacheHit && cold.SourceMetadata is not null && cold.EncodedBytes is { Length: > 0 },
                "Expected real cold generation and output.");
            var metadata = cold.SourceMetadata!;
            var encoded = cold.EncodedBytes!;
            var timing = cold.WorkTimings ?? throw new InvalidOperationException("Missing real pipeline timings.");
            Require(after.Generated == before.Generated + 1 && after.SourceOpens == before.SourceOpens + 1 && after.Failed == before.Failed,
                "Cold source accounting mismatch.");
            Require(cold.Width <= 256 && cold.Height <= 256 && Math.Max(cold.Width, cold.Height) == 256, "GridSmall dimensions changed.");
            var byteHash = Hash(encoded);
            using var decoded = NetVips.Image.NewFromBuffer(encoded, "");
            var pixelHash = Hash(decoded.WriteToMemory<byte>());
            referenceBytes ??= byteHash;
            referencePixels ??= pixelHash;
            Require(referenceBytes == byteHash && referencePixels == pixelHash, "Same source output changed.");
            Console.WriteLine(FormattableString.Invariant(
                $"[cold] fixture={name} healthy={healthy} sample={i} total_ms={coldMs:F3} admit_ms={timing.QueueAdmissionMilliseconds:F3} queue_ms={timing.WorkerQueueMilliseconds:F3} metadata_ms={timing.SourceMetadataMilliseconds:F3} key_ms={timing.SourceKeyWaitMilliseconds:F3} setup_ms={timing.NativeSetupMilliseconds:F3} render_encode_ms={timing.RenderEncodeMilliseconds:F3} hashed_bytes={after.MetadataBytesHashed - before.MetadataBytesHashed} identity={FileSourceIdentityProbe.GetKind(metadata.SourceIdentity)} session_only={cold.SessionOnlyRaster} encoded_bytes={encoded.Length} output_w={cold.Width} output_h={cold.Height} peak_ws={coldPeak} prior_peak_ws={beforePeak} vips_highwater={nativePeak} allocated={deltaAlloc} encoded_sha={byteHash} pixels_sha={pixelHash}"));
            // Do not warm-hit until after the unmodified cold generation and its witness.
            start = Stopwatch.GetTimestamp();
            var warm = await pipeline.RequestAsync(source.WithMetadata(metadata), profile, ThumbnailPriority.Foreground).ConfigureAwait(false);
            var warmMs = Ms(start);
            Require(warm.EncodedBytes is { Length: > 0 } && Hash(warm.EncodedBytes) == byteHash, "Warm output differs.");
            Require(!healthy || warm.CacheHit, "Expected a healthy session warm hit.");
            var end = pipeline.Diagnostics;
            Console.WriteLine(FormattableString.Invariant(
                $"[warm] fixture={name} healthy={healthy} sample={i} ms={warmMs:F3} hit={warm.CacheHit} hashed_bytes={end.MetadataBytesHashed - after.MetadataBytesHashed} source_opens={end.SourceOpens - after.SourceOpens}"));
        }
        Console.WriteLine(FormattableString.Invariant(
            $"[cache] fixture={name} healthy={healthy} entries={pipeline.MemoryCacheStats.EntryCount} encoded_bytes={pipeline.MemoryCacheStats.EncodedBytes} limit={pipeline.MemoryCacheStats.ByteLimit}"));
        // Separate warm-native microprobe: force realization of the same 256 raster,
        // then time the same WebP encoder. Not another product route or speed A/B.
        if (healthy)
        {
            for (int i = 0; i < 3; i++)
            {
                var start = Stopwatch.GetTimestamp();
                using var thumb = NetVips.Image.Thumbnail(path, profile.MaxWidth, height: profile.MaxHeight,
                    size: Enums.Size.Down, noRotate: false, linear: profile.LinearLight,
                    outputProfile: "srgb", failOn: Enums.FailOn.Error);
                var setup = Ms(start);
                start = Stopwatch.GetTimestamp();
                using var realized = thumb.CopyMemory();
                var eval = Ms(start);
                start = Stopwatch.GetTimestamp();
                var bytes = realized.WebpsaveBuffer(q: profile.Quality, smartSubsample: true, keep: Enums.ForeignKeep.None);
                var encode = Ms(start);
                using var decoded = NetVips.Image.NewFromBuffer(bytes, "");
                var digest = Hash(decoded.WriteToMemory<byte>());
                Console.WriteLine(FormattableString.Invariant(
                    $"[split] fixture={name} sample={i} setup_ms={setup:F3} materialize_ms={eval:F3} encode_ms={encode:F3} bytes_equal={Hash(bytes) == referenceBytes} pixels_equal={digest == referencePixels}"));
            }
        }
        Console.WriteLine($"[source-after] fixture={name} source_sha={Digest(path)}");
    }
    finally
    {
        if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true);
    }
}

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
Require(OperatingSystem.IsWindows(), "Windows NativeAOT diagnostic only.");
VipsRuntimePolicy.EnsureConfigured();
Require(VipsRuntimePolicy.IsProcessLifetimePinned, "Native module must be pinned.");
if (args.Length == 2 && args[0] == "--prepare") Prepare(args[1]);
else if (args.Length == 4 && args[0] == "--measure")
{
    Require(args[3] is "healthy" or "proof", "Explicit observation mode required.");
    await RunAsync(args[1], args[2], args[3] == "healthy").ConfigureAwait(false);
}
else throw new ArgumentException("Use --prepare ROOT or --measure ROOT FIXTURE healthy|proof.");
