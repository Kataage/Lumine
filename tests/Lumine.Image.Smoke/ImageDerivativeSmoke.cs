using System.Buffers.Binary;
using System.Text;
using Lumine.Image;
using NetVips;

internal static class ImageDerivativeSmoke
{
    internal static async Task RunAsync(string root, bool includeLarge = true)
    {
        var sourcePath = Path.Combine(root, "derivative-source.png");
        var mosaicFolder = Directory.CreateDirectory(Path.Combine(root, "mosaic")).FullName;
        var watermarkFolder = Directory.CreateDirectory(Path.Combine(root, "watermark")).FullName;
        const int width = 8, height = 6;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 4;
            pixels[i] = (byte)(x * 20);
            pixels[i + 1] = (byte)(y * 30);
            pixels[i + 2] = 50;
            pixels[i + 3] = 255;
        }
        using (var memory = NetVips.Image.NewFromMemory(pixels, width, height, 4, Enums.BandFormat.Uchar))
        using (var image = memory.Copy(interpretation: Enums.Interpretation.Srgb))
            image.Pngsave(sourcePath);
        const string metadataSentinel = "LUMINE-UNPROCESSED-SOURCE-METADATA";
        AddPngText(sourcePath, metadataSentinel);
        var original = await File.ReadAllBytesAsync(sourcePath);
        Require(original.AsSpan().IndexOf(Encoding.ASCII.GetBytes(metadataSentinel)) >= 0,
            "Source metadata fixture was not actually present.");
        var stat = new FileInfo(sourcePath);
        var source = new FullResolutionSource(sourcePath, stat.Length, stat.LastWriteTimeUtc.Ticks);
        var preview = await ImageDerivativeExporter.LoadPreviewAsync(source, 4, 4096);
        Require(preview.Width == 4 && preview.Height == 3 && preview.SourceWidth == width &&
            preview.SourceHeight == height && !string.IsNullOrWhiteSpace(preview.SourceIdentity),
            "Derivative preview dimensions or source identity mismatch.");
        for (var y = 0; y < preview.Height; y++)
        for (var x = 0; x < preview.Width; x++)
        {
            var input = (y * 2 * width + x * 2) * 4;
            var output = (y * preview.Width + x) * 4;
            Require(preview.Rgba.AsSpan(output, 4).SequenceEqual(pixels.AsSpan(input, 4)),
                "Preview sampled the wrong oriented source pixel.");
        }
        var region = new ImagePixelRegion(2, 1, 3, 3);
        var mosaic = Path.Combine(mosaicFolder, "derivative-source-mosaic.png");
        var watermark = Path.Combine(watermarkFolder, "derivative-source-watermark.png");
        Require(await ImageDerivativeExporter.ExportMosaicAsync(source, mosaic, [region], 2, 4096) == mosaic,
            "Mosaic destination changed.");
        using (var result = NetVips.Image.NewFromFile(mosaic))
        {
            Require(result.Width == width && result.Height == height && result.Bands == 4,
                "Mosaic changed dimensions or alpha.");
            var actual = result.WriteToMemory<byte>();
            for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var i = (y * width + x) * 4;
                var inside = x >= 2 && x < 5 && y >= 1 && y < 4;
                var red = inside && x < 4 ? 50 : pixels[i];
                var green = inside && y < 3 ? 45 : pixels[i + 1];
                Require(actual[i] == red && actual[i + 1] == green
                    && actual[i + 2] == 50 && actual[i + 3] == 255,
                    $"Mosaic pixel mismatch at {x},{y}");
            }
            Require(!result.Contains("exif-data") && !result.Contains("xmp-data"),
                "Derivative retained unexpected source metadata.");
        }
        byte[] overlay = [200, 0, 0, 128, 12, 34, 56, 0];
        await ImageDerivativeExporter.ExportWatermarkAsync(source, watermark,
            new ImagePixelRegion(3, 2, 2, 1), overlay, 255, 4096);
        using (var result = NetVips.Image.NewFromFile(watermark))
        {
            var actual = result.WriteToMemory<byte>();
            var target = (2 * width + 3) * 4;
            Require(actual[target] == 130 && actual[target + 1] == 30
                && actual[target + 2] == 25 && actual[target + 3] == 255,
                "Watermark source-over mismatch.");
            for (var i = 0; i < actual.Length; i++)
                if (i < target || i >= target + 4)
                    Require(actual[i] == pixels[i], "Watermark modified pixels outside its nontransparent mask.");
        }
        var previous = await File.ReadAllBytesAsync(mosaic);
        var watermarkBytes = await File.ReadAllBytesAsync(watermark);
        var sentinel = Encoding.ASCII.GetBytes(metadataSentinel);
        Require(previous.AsSpan().IndexOf(sentinel) < 0 && watermarkBytes.AsSpan().IndexOf(sentinel) < 0,
            "The derivative retained source metadata text.");
        await ExpectAsync<IOException>(() => ImageDerivativeExporter.ExportMosaicAsync(source, mosaic, [region], 16, 4096));
        var recorded = await File.ReadAllBytesAsync(mosaic);
        Require(previous.SequenceEqual(recorded), "Existing derivative overwritten.");
        await ExpectAsync<IOException>(() => ImageDerivativeExporter.ExportMosaicAsync(source, sourcePath, [region], 2, 4096));
        var invalid = Path.Combine(mosaicFolder, "invalid.png");
        var sixteen = Path.Combine(root, "derivative-16bit.png");
        using (var black = NetVips.Image.Black(4, 4, bands: 3))
        using (var high = black.Cast(Enums.BandFormat.Ushort))
            high.Pngsave(sixteen, bitdepth: 16);
        var highInfo = new FileInfo(sixteen);
        await ExpectAsync<NotSupportedException>(() => ImageDerivativeExporter.ExportMosaicAsync(
            new FullResolutionSource(sixteen, highInfo.Length, highInfo.LastWriteTimeUtc.Ticks),
            invalid, [new ImagePixelRegion(0, 0, 4, 4)], 2, 4096));

        await ExpectAsync<ArgumentException>(() => ImageDerivativeExporter.ExportMosaicAsync(source, invalid,
            [new ImagePixelRegion(0, 0, width + 1, 1)], 2, 4096));
        await ExpectAsync<FullResolutionBudgetExceededException>(() =>
            ImageDerivativeExporter.ExportMosaicAsync(source, invalid, [region], 2, 32));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectAsync<OperationCanceledException>(() => ImageDerivativeExporter.ExportMosaicAsync(
            source, invalid, [region], 2, 4096, cancelled.Token));
        Require(!File.Exists(invalid) && !Directory.EnumerateFiles(mosaicFolder, "*.tmp").Any()
            && !Directory.EnumerateFiles(watermarkFolder, "*.tmp").Any(), "Failed export left an output or temp.");
        var sourceAfter = await File.ReadAllBytesAsync(sourcePath);
        Require(original.SequenceEqual(sourceAfter), "Original source modified.");

        // Two simultaneous exports target one new name. Exactly one may
        // publish; the losing attempt must neither overwrite nor leave temp.
        var collision = Path.Combine(mosaicFolder, "collision.png");
        async Task<bool> TryCollisionAsync()
        {
            try
            {
                await ImageDerivativeExporter.ExportMosaicAsync(source, collision, [region], 2, 4096);
                return true;
            }
            catch (IOException) { return false; }
        }
        var outcomes = await Task.WhenAll(TryCollisionAsync(), TryCollisionAsync());
        Require(outcomes.Count(static success => success) == 1 && File.Exists(collision)
            && !Directory.EnumerateFiles(mosaicFolder, "*.tmp").Any(), "Concurrent collision guard failed.");

        byte[] opacityPixel = [100, 100, 100, 255];
        ImageDerivativePixels.ApplyWatermark(opacityPixel, 1, 1, new byte[] { 200, 0, 0, 255 },
            new ImagePixelRegion(0, 0, 1, 1), 128);
        Require(opacityPixel.SequenceEqual(new byte[] { 150, 50, 50, 255 }), "Adjustable opacity source-over mismatch.");


        // Direct alpha control: transparent blue cannot influence a visible red average.
        byte[] alpha = [255, 0, 0, 255, 0, 0, 255, 0];
        ImageDerivativePixels.ApplyMosaic(alpha, 2, 1, [new ImagePixelRegion(0, 0, 2, 1)], 2);
        Require(alpha.SequenceEqual(new byte[] { 255, 0, 0, 128, 255, 0, 0, 128 }),
            "Mosaic used invisible color.");
        Console.WriteLine("[image-derivative] PASS independent pixel oracle, alpha, separate folders, no overwrite, source preserved, cancellation and bounds");
        if (includeLarge) await RunLargeAsync(root);

    }

    // Independent, legal PNG tEXt fixture: insert after IHDR, with CRC.
    private static void AddPngText(string path, string value)
    {
        var source = File.ReadAllBytes(path);
        var data = Encoding.ASCII.GetBytes("Comment\0" + value);
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        "tEXt"u8.CopyTo(chunk.AsSpan(4));
        data.CopyTo(chunk.AsSpan(8));
        uint crc = uint.MaxValue;
        foreach (var b in chunk.AsSpan(4, 4 + data.Length))
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xedb88320u);
        }
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), ~crc);
        using var output = File.Create(path);
        output.Write(source.AsSpan(0, 33));
        output.Write(chunk);
        output.Write(source.AsSpan(33));
    }

    private static async Task RunLargeAsync(string root)
    {
        const int width = 2400, height = 2800;
        var rgba = new byte[width * height * 4];
        new Random(843).NextBytes(rgba);
        for (var i = 3; i < rgba.Length; i += 4) rgba[i] = 255;
        var originalPath = Path.Combine(root, "derivative-20mb-source.png");
        using (var memory = NetVips.Image.NewFromMemory(rgba, width, height, 4, Enums.BandFormat.Uchar))
        using (var image = memory.Copy(interpretation: Enums.Interpretation.Srgb))
            image.Pngsave(originalPath, compression: 6, keep: Enums.ForeignKeep.None);
        var file = new FileInfo(originalPath);
        Require(file.Length > 16L * 1024 * 1024 && file.Length < 35L * 1024 * 1024,
            "Large image fixture no longer represents the intended 20 MB class.");
        byte[] before;
        await using (var stream = File.OpenRead(originalPath))
            before = await System.Security.Cryptography.SHA256.HashDataAsync(stream);
        var source = new FullResolutionSource(originalPath, file.Length, file.LastWriteTimeUtc.Ticks);
        var output = Path.Combine(root, "derivative-20mb-mosaic.png");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await ImageDerivativeExporter.ExportMosaicAsync(source, output,
            [new ImagePixelRegion(800, 1000, 512, 512)], 64, 64L * 1024 * 1024);
        watch.Stop();
        using (var decoded = NetVips.Image.NewFromFile(output))
        {
            Require(decoded.Width == width && decoded.Height == height && decoded.Bands == 4,
                "Large derivative dimensions changed.");
            var bytes = decoded.WriteToMemory<byte>();
            for (var y = 0; y < height; y++)
            {
                var start = y * width * 4;
                if (y < 1000 || y >= 1512)
                    Require(bytes.AsSpan(start, width * 4).SequenceEqual(rgba.AsSpan(start, width * 4)), "Large mosaic modified outside rows.");
                else
                {
                    Require(bytes.AsSpan(start, 800 * 4).SequenceEqual(rgba.AsSpan(start, 800 * 4)), "Large mosaic modified left edge.");
                    var end = start + 1312 * 4;
                    Require(bytes.AsSpan(end, (width - 1312) * 4).SequenceEqual(rgba.AsSpan(end, (width - 1312) * 4)), "Large mosaic modified right edge.");
                }
            }
        }
        byte[] after;
        await using (var stream = File.OpenRead(originalPath))
            after = await System.Security.Cryptography.SHA256.HashDataAsync(stream);
        Require(before.SequenceEqual(after), "Large source changed during export.");
        Console.WriteLine(FormattableString.Invariant(
            $"[image-derivative-large] PASS synthetic_source_bytes={file.Length} width={width} height={height} mosaic_ms={watch.Elapsed.TotalMilliseconds:F1}"));
    }

    private static async Task ExpectAsync<TException>(Func<Task> action) where TException : Exception
    {
        try { await action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
