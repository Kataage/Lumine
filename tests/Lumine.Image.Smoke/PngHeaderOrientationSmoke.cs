using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class PngHeaderOrientationSmoke
{
    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    internal static async Task RunAsync(string root)
    {
        var fixtures = Path.Combine(root, "png-header-orientation-contract");
        await RunPhaseAsync("prepare", fixtures).ConfigureAwait(false);
        await RunPhaseAsync("probe", fixtures).ConfigureAwait(false);
    }

    private static async Task RunPhaseAsync(string mode, string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        if (mode == "prepare")
        {
            Directory.CreateDirectory(root);
            Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Fixture root must be empty.");
            var data = new byte[33 * 17 * 3];
            new Random(45).NextBytes(data);
            using var raw = NetVips.Image.NewFromMemory<byte>(data, 33, 17, 3, Enums.BandFormat.Uchar);
            using var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
            var png = Path.Combine(root, "plain.png");
            rgb.Pngsave(png, keep: Enums.ForeignKeep.None);
            rgb.Jpegsave(Path.Combine(root, "plain.jpg"), keep: Enums.ForeignKeep.None);
            rgb.Webpsave(Path.Combine(root, "plain.webp"), keep: Enums.ForeignKeep.None);
            rgb.Tiffsave(Path.Combine(root, "plain.tiff"), keep: Enums.ForeignKeep.None);
            using (var p3 = rgb.IccTransform("p3", inputProfile: "srgb"))
                p3.Pngsave(Path.Combine(root, "icc.png"), keep: Enums.ForeignKeep.Icc);
            using (var high = rgb.Cast(Enums.BandFormat.Ushort))
                high.Pngsave(Path.Combine(root, "16bit.png"), bitdepth: 16, keep: Enums.ForeignKeep.None);
            using (var grey = NetVips.Image.Black(33, 17))
                grey.Pngsave(Path.Combine(root, "gray.png"), keep: Enums.ForeignKeep.None);
            var alpha = new byte[33 * 17 * 4];
            new Random(46).NextBytes(alpha);
            using (var pixels = NetVips.Image.NewFromMemory<byte>(alpha, 33, 17, 4, Enums.BandFormat.Uchar))
            using (var rgba = pixels.Copy(interpretation: Enums.Interpretation.Srgb))
                rgba.Pngsave(Path.Combine(root, "rgba.png"), keep: Enums.ForeignKeep.None);

            var plain = await File.ReadAllBytesAsync(png).ConfigureAwait(false);
            for (var n = 1; n <= 9; n++)
            {
                var tagged = AddExifOrientation(plain, n);
                await File.WriteAllBytesAsync(Path.Combine(root, $"orientation-{n}.png"), tagged).ConfigureAwait(false);
            }
            return;
        }
        Require(mode == "probe", "Unknown mode.");
        var files = Directory.EnumerateFiles(root).Order(StringComparer.Ordinal).Select(static path => new FileInfo(path)).ToArray();
        Require(files.Length == 17, "Fixture count changed.");
        var cache = new ThumbnailCache(Path.Combine(Path.GetTempPath(), "lumine-orient-" + Guid.NewGuid().ToString("N")));
        try
        {
            await using var pipeline = new ThumbnailPipeline(cache, new ThumbnailPipelineOptions
            {
                WorkerCount = 1,
                QueueCapacity = 8,
                StorageMode = ThumbnailStorageMode.MemoryOnly,
                EncodedMemoryByteLimit = 32L * 1024 * 1024
            });
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var taggedCount = 0;
            var plainPngCount = 0;
            for (var i = 0; i < files.Length; i++)
            {
                var info = files[i];
                using var snapshot = ImageSourceSnapshot.Open(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks, null, CancellationToken.None);
                using var raw = NetVips.Image.NewFromFile(info.FullName, access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
                using var legacy = raw.Autorot();
                var hasOrientation = raw.Contains("orientation");
                Require(snapshot.Metadata.Width == legacy.Width
                    && snapshot.Metadata.Height == legacy.Height
                    && snapshot.Metadata.RawWidth == raw.Width
                    && snapshot.Metadata.RawHeight == raw.Height
                    && snapshot.Metadata.HasAlpha == legacy.HasAlpha()
                    && snapshot.HasEmbeddedIcc == raw.Contains("icc-profile-data"),
                    "Header metadata differs from exact native autorotation oracle.");
                if (info.Name.StartsWith("orientation-", StringComparison.Ordinal) && info.Name != "orientation-9.png")
                {
                    var tag = int.Parse(info.Name.AsSpan(12, 1), CultureInfo.InvariantCulture);
                    Require(hasOrientation && snapshot.Orientation == tag
                        && legacy.Width == (tag >= 5 ? 17 : 33)
                        && legacy.Height == (tag >= 5 ? 33 : 17), "EXIF fixture orientation was not exercised.");
                    taggedCount++;
                }
                if (snapshot.Metadata.Format == "png" && !hasOrientation
                    && !info.Name.StartsWith("orientation-", StringComparison.Ordinal))
                {
                    Require(snapshot.Orientation == 1, "Untagged PNG orientation was changed.");
                    plainPngCount++;
                }
                var result = await pipeline.RequestAsync(
                    new ThumbnailSource(i + 1, 1, info.FullName, info.Length, info.LastWriteTimeUtc.Ticks),
                    ThumbnailProfiles.GridSmall).ConfigureAwait(false);
                Require(result.EncodedBytes is { Length: > 0 } && result.Width == legacy.Width
                    && result.Height == legacy.Height && result.SourceMetadata == snapshot.Metadata,
                    "Exact source thumbnail dimensions or metadata differ.");
                using var nativeThumb = NetVips.Image.Thumbnail(
                    info.FullName, 256, height: 256, size: Enums.Size.Down,
                    noRotate: false, linear: false, outputProfile: "srgb", failOn: Enums.FailOn.Error);
                var nativeBytes = nativeThumb.WebpsaveBuffer(q: 80, smartSubsample: true, keep: Enums.ForeignKeep.None);
                Require(result.EncodedBytes!.AsSpan().SequenceEqual(nativeBytes),
                    "Thumbnail output differs from direct native rendering oracle.");
                using var file = File.OpenRead(info.FullName);
                digest.AppendData(SHA256.HashData(file));
                digest.AppendData(SHA256.HashData(result.EncodedBytes!));
                digest.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                    $"{info.Name}|{snapshot.Metadata.Width}|{snapshot.Metadata.Height}|{snapshot.Metadata.RawWidth}|{snapshot.Metadata.RawHeight}|{snapshot.Metadata.HasAlpha}|{snapshot.Metadata.Format}|{snapshot.Orientation}|{snapshot.HasEmbeddedIcc}|{snapshot.DecodedSourceBytes}|{snapshot.Metadata.SourceIdentity}")));
                Console.WriteLine($"[orientation-fixture] name={info.Name} orientation={snapshot.Orientation} tagged={hasOrientation} width={snapshot.Metadata.Width} height={snapshot.Metadata.Height} alpha={snapshot.Metadata.HasAlpha} icc={snapshot.HasEmbeddedIcc}");
            }
            Require(taggedCount == 8 && plainPngCount == 5, "Incomplete tagged/untagged coverage.");
            Console.WriteLine($"[orientation-parity] digest={Convert.ToHexStringLower(digest.GetHashAndReset())} cases={files.Length} tagged={taggedCount} untagged_png={plainPngCount}");
        }
        finally
        {
            Directory.Delete(cache.RootPath, recursive: true);
        }
    }

    private static byte[] AddExifOrientation(byte[] png, int value)
    {
        // Synthetic little-endian TIFF with one Orientation SHORT entry.
        byte[] tiff = [73, 73, 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)value, 0, 0, 0, 0, 0, 0, 0];
        var chunk = new byte[12 + tiff.Length];
        BinaryPrimitives.WriteInt32BigEndian(chunk, tiff.Length);
        "eXIf"u8.CopyTo(chunk.AsSpan(4, 4));
        tiff.CopyTo(chunk, 8);
        var crc = uint.MaxValue;
        foreach (var b in chunk.AsSpan(4, 4 + tiff.Length))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xedb88320u ^ (crc >> 1) : crc >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + tiff.Length), ~crc);
        const int afterIhdr = 33;
        Require(png.AsSpan(12, 4).SequenceEqual("IHDR"u8), "Invalid generated PNG.");
        var result = new byte[png.Length + chunk.Length];
        png.AsSpan(0, afterIhdr).CopyTo(result);
        chunk.CopyTo(result, afterIhdr);
        png.AsSpan(afterIhdr).CopyTo(result.AsSpan(afterIhdr + chunk.Length));
        return result;
    }
}
