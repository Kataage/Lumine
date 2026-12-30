using Lumine.Image;
using NetVips;

internal static class ImageDerivativeSmoke
{
    internal static async Task RunAsync(string root)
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
        var original = await File.ReadAllBytesAsync(sourcePath);
        var stat = new FileInfo(sourcePath);
        var source = new FullResolutionSource(sourcePath, stat.Length, stat.LastWriteTimeUtc.Ticks);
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
        await ExpectAsync<IOException>(() => ImageDerivativeExporter.ExportMosaicAsync(source, mosaic, [region], 16, 4096));
        var recorded = await File.ReadAllBytesAsync(mosaic);
        Require(previous.SequenceEqual(recorded), "Existing derivative overwritten.");
        await ExpectAsync<IOException>(() => ImageDerivativeExporter.ExportMosaicAsync(source, sourcePath, [region], 2, 4096));
        var invalid = Path.Combine(mosaicFolder, "invalid.png");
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

        // Direct alpha control: transparent blue cannot influence a visible red average.
        byte[] alpha = [255, 0, 0, 255, 0, 0, 255, 0];
        ImageDerivativePixels.ApplyMosaic(alpha, 2, 1, [new ImagePixelRegion(0, 0, 2, 1)], 2);
        Require(alpha.SequenceEqual(new byte[] { 255, 0, 0, 128, 255, 0, 0, 128 }),
            "Mosaic used invisible color.");
        Console.WriteLine("[image-derivative] PASS independent pixel oracle, alpha, separate folders, no overwrite, source preserved, cancellation and bounds");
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
