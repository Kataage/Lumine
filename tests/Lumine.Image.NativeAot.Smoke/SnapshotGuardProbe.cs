using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Core;
using Lumine.Image;
using NetVips;

internal static class SnapshotGuardProbe
{
    private const int Width = 2400;
    private const int Height = 2800;

    internal static void Run(string mode, string root)
    {
        VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
        if (mode == "prepare")
        {
            Directory.CreateDirectory(root);
            Require(!Directory.EnumerateFileSystemEntries(root).Any(), "Fixture directory must be empty.");
            for (var i = 0; i < 4; i++)
            {
                var data = new byte[Width * Height * 3];
                new Random(300 + i).NextBytes(data);
                using var raw = NetVips.Image.NewFromMemory<byte>(data, Width, Height, 3, Enums.BandFormat.Uchar);
                using var rgb = raw.Copy(interpretation: Enums.Interpretation.Srgb);
                rgb.Pngsave(Path.Combine(root, $"source-{i}.png"), compression: 0, keep: Enums.ForeignKeep.None);
            }
            var bmp = new byte[54 + Width * Height * 3];
            bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), bmp.Length);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), Width);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), Height);
            BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(26, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(bmp.AsSpan(28, 2), 24);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), Width * Height * 3);
            new Random(304).NextBytes(bmp.AsSpan(54));
            File.WriteAllBytes(Path.Combine(root, "source.bmp"), bmp);
            return;
        }
        Require(mode == "probe", "Unknown mode.");
        var inputs = Directory.EnumerateFiles(root, "source*").Order(StringComparer.Ordinal).Select(static path => new FileInfo(path)).ToArray();
        Require(inputs.Length == 5 && inputs.All(static x => x.Length is > 19_000_000 and < 22_000_000), "Unexpected files.");
        var expected = new SourceTechnicalMetadata[inputs.Length];
        using var signature = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var index = 0; index < inputs.Length; index++)
        {
            var info = inputs[index];
            using var snapshot = Open(info);
            Require(snapshot.Metadata.Width == Width && snapshot.Metadata.Height == Height
                && !snapshot.Metadata.HasAlpha && snapshot.Orientation == 1 && !snapshot.HasEmbeddedIcc,
                "Metadata differs.");
            expected[index] = snapshot.Metadata;
            using var source = File.OpenRead(info.FullName);
            var bytes = SHA256.HashData(source);
            signature.AppendData(bytes);
            signature.AppendData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture,
                $"{snapshot.Metadata.Width}|{snapshot.Metadata.Height}|{snapshot.Metadata.RawWidth}|{snapshot.Metadata.RawHeight}|{snapshot.Metadata.HasAlpha}|{snapshot.Metadata.Format}|{snapshot.Metadata.SourceIdentity}|{snapshot.Metadata.UsedFullHash}|{snapshot.Metadata.BytesHashed}|{snapshot.Orientation}|{snapshot.HasEmbeddedIcc}|{snapshot.DecodedSourceBytes}")));
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    using var unexpected = new FileStream(info.FullName, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                    throw new InvalidOperationException("Stable guard permitted source write access.");
                }
                catch (IOException)
                {
                    // Expected sharing violation while guard is held.
                }
            }
        }
        Console.WriteLine($"[snapshot-guard-parity] digest={Convert.ToHexStringLower(signature.GetHashAndReset())} files={inputs.Length} fast={expected.Count(static x => !x.UsedFullHash)}");
        try
        {
            using var bad = ImageSourceSnapshot.Open(inputs[0].FullName, inputs[0].Length + 1,
                inputs[0].LastWriteTimeUtc.Ticks, null, CancellationToken.None);
            throw new InvalidOperationException("Stale size not rejected.");
        }
        catch (ImageSourceChangedException) { }
        try
        {
            using var bad = ImageSourceSnapshot.Open(inputs[0].FullName, inputs[0].Length,
                inputs[0].LastWriteTimeUtc.Ticks, "wrong-identity", CancellationToken.None);
            throw new InvalidOperationException("Wrong identity not rejected.");
        }
        catch (ImageSourceChangedException) { }
        try
        {
            using var bad = ImageSourceSnapshot.Open(inputs[0].FullName, inputs[0].Length,
                inputs[0].LastWriteTimeUtc.Ticks, null, new CancellationToken(true));
            throw new InvalidOperationException("Cancellation ignored.");
        }
        catch (OperationCanceledException) { }
        foreach (var format in new[] { "png", "bmp" })
        {
            var indices = Enumerable.Range(0, inputs.Length).Where(i => expected[i].Format == format).ToArray();
            Require(indices.Length > 0, "Missing case.");
            for (var i = 0; i < 20; i++)
            {
                using var snapshot = Open(inputs[indices[i % indices.Length]]);
            }
            const int iterations = 256;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            for (var i = 0; i < iterations; i++)
            {
                var index = indices[i % indices.Length];
                using var snapshot = Open(inputs[index]);
                Require(snapshot.Metadata == expected[index], "Repeated snapshot changed source metadata.");
            }
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Console.WriteLine(FormattableString.Invariant($"[snapshot-guard-benchmark] format={format} iterations={iterations} elapsed_ms={elapsed:F3} allocated={bytes}"));
        }
        Console.WriteLine("[snapshot-guard] source lock, wrong identity, stale length, cancellation PASS");
    }

    private static ImageSourceSnapshot Open(FileInfo input) =>
        ImageSourceSnapshot.Open(input.FullName, input.Length, input.LastWriteTimeUtc.Ticks, null, CancellationToken.None);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
