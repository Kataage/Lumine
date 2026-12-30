using NetVips;

namespace Lumine.Image;

public enum ImageDerivativeKind
{
    Mosaic = 0,
    Watermark = 1
}

/// <summary>Creates a flattened sRGB PNG without retaining source metadata or overwriting a file.</summary>
public static class ImageDerivativeExporter
{
    public const long MaxWatermarkRgbaBytes = 32L * 1024 * 1024;

    public static Task<string> ExportMosaicAsync(
        FullResolutionSource source, string destination,
        IReadOnlyList<ImagePixelRegion> regions, int blockSize,
        long maxDecodedBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(regions);
        // Freeze the user's region list before any asynchronous work.
        if (regions.Count is < 1 or > ImageDerivativePixels.MaximumMosaicRegions)
            throw new ArgumentOutOfRangeException(nameof(regions));
        var selected = regions.ToArray();
        return ExportAsync(source, destination, maxDecodedBytes,
            (pixels, width, height, token) =>
                ImageDerivativePixels.ApplyMosaic(pixels, width, height, selected, blockSize, token),
            cancellationToken);
    }

    public static Task<string> ExportWatermarkAsync(
        FullResolutionSource source, string destination,
        ImagePixelRegion placement, byte[] overlayRgba, byte opacity,
        long maxDecodedBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(overlayRgba);
        if (overlayRgba.LongLength > MaxWatermarkRgbaBytes)
            throw new ArgumentOutOfRangeException(nameof(overlayRgba));
        // Freeze caller-owned raster data; the task can outlive its dialog.
        var overlay = (byte[])overlayRgba.Clone();
        return ExportAsync(source, destination, maxDecodedBytes,
            (pixels, width, height, token) =>
                ImageDerivativePixels.ApplyWatermark(pixels, width, height, overlay, placement, opacity, token),
            cancellationToken);
    }

    public sealed record Preview(
        int Width, int Height, int SourceWidth, int SourceHeight,
        string SourceIdentity, byte[] Rgba);

    /// <summary>Bounded preview in oriented coordinates, never a mutable source image.</summary>
    public static async Task<Preview> LoadPreviewAsync(
        FullResolutionSource source, int maximumDimension, long maxDecodedBytes,
        CancellationToken cancellationToken = default)
    {
        if (maximumDimension is < 1 or > 2048)
            throw new ArgumentOutOfRangeException(nameof(maximumDimension));
        using var prepared = await FullResolutionDecoder.PrepareAsync(source, cancellationToken)
            .ConfigureAwait(false);
        ValidateSingleEightBitRaster(prepared);
        var info = prepared.Info;
        // The preview's geometry/mask belongs to this exact file content,
        // not just the weak Windows file-ID and timestamp tuple.
        var verifiedIdentity = await Task.Run(
            () => prepared.Snapshot.GetVerifiedContentIdentity(cancellationToken),
            cancellationToken).ConfigureAwait(false);
        var longest = Math.Max(info.Width, info.Height);
        var width = Math.Max(1, (int)Math.Min(info.Width, (long)info.Width * maximumDimension / longest));
        var height = Math.Max(1, (int)Math.Min(info.Height, (long)info.Height * maximumDimension / longest));
        var pixels = new byte[checked(width * height * 4)];
        var nextRow = 0;
        await FullResolutionDecoder.DecodePreparedAsync(prepared, maxDecodedBytes, stripe =>
        {
            if (stripe.Width != info.Width || stripe.RowBytes != checked(info.Width * 4))
                throw new InvalidDataException("Unexpected preview source stripe.");
            while (nextRow < height)
            {
                var sourceY = (int)((long)nextRow * info.Height / height);
                if (sourceY >= stripe.Y + stripe.Height) break;
                if (sourceY < stripe.Y) throw new InvalidDataException("Missing preview source row.");
                var rowOffset = checked((sourceY - stripe.Y) * stripe.RowBytes);
                for (var x = 0; x < width; x++)
                {
                    var sourceX = (int)((long)x * info.Width / width);
                    stripe.RgbaBytes.AsSpan(rowOffset + sourceX * 4, 4)
                        .CopyTo(pixels.AsSpan((nextRow * width + x) * 4, 4));
                }
                nextRow++;
            }
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (nextRow != height) throw new InvalidDataException("Incomplete preview decode.");
        return new Preview(width, height, info.Width, info.Height,
            verifiedIdentity, pixels);
    }

    private static void ValidateSingleEightBitRaster(FullResolutionPreparedSource prepared)
    {
        if (prepared.Snapshot.BmpInfo is not null) return;
        using var image = NetVips.Image.NewFromFile(prepared.Snapshot.SourcePath,
            access: Enums.Access.Sequential, failOn: Enums.FailOn.Error);
        if (image.Contains("n-pages") &&
            (image.Get("n-pages") is not int pages || pages != 1))
            throw new NotSupportedException("Derivative export requires a single-frame image.");
        if (image.Format != Enums.BandFormat.Uchar)
            throw new NotSupportedException("Derivative export requires eight-bit image samples.");
    }

    private static async Task<string> ExportAsync(
        FullResolutionSource source, string destination, long maxDecodedBytes,
        Action<byte[], int, int, CancellationToken> transform,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxDecodedBytes);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(destination))
            throw new ArgumentException("An absolute destination is required.", nameof(destination));
        destination = Path.GetFullPath(destination);
        var directory = Path.GetDirectoryName(destination)
            ?? throw new ArgumentException("A destination folder is required.", nameof(destination));
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException("The configured export folder does not exist.");
        if (!string.Equals(Path.GetExtension(destination), ".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The derivative must use the PNG extension.", nameof(destination));
        // Final Move(false) is the ownership guard even against hard links,
        // case aliases, or a file created after the initial check.
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The destination already exists; no file was overwritten.");

        using var prepared = await FullResolutionDecoder.PrepareAsync(source, cancellationToken)
            .ConfigureAwait(false);
        var info = prepared.Info;
        ValidateSingleEightBitRaster(prepared);
        var limit = Math.Min(maxDecodedBytes, Array.MaxLength);
        if (info.EstimatedRgbaBytes > limit)
            throw new FullResolutionBudgetExceededException(
                info.Width, info.Height, info.EstimatedRgbaBytes, limit);
        var pixels = GC.AllocateUninitializedArray<byte>(checked((int)info.EstimatedRgbaBytes));
        var nextRow = 0;
        await FullResolutionDecoder.DecodePreparedAsync(prepared, limit, stripe =>
        {
            if (stripe.Y != nextRow || stripe.Width != info.Width
                || stripe.RowBytes != checked(info.Width * 4)
                || stripe.Height <= 0 || stripe.Height > info.Height - nextRow
                || stripe.RgbaBytes.Length != checked(stripe.Height * stripe.RowBytes))
                throw new InvalidDataException("Unexpected decoded image stripe.");
            stripe.RgbaBytes.AsSpan().CopyTo(pixels.AsSpan(checked(stripe.Y * stripe.RowBytes)));
            nextRow += stripe.Height;
        }, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (nextRow != info.Height)
            throw new InvalidDataException("Incomplete source decode.");

        return await Task.Run(() =>
        {
            transform(pixels, info.Width, info.Height, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            // No original metadata is copied: the encoder sees only the new
            // oriented RGBA raster. In particular, embedded previews and
            // generation metadata cannot retain an unprocessed image.
            var tempPath = Path.Combine(directory, ".lumine-derivative-" + Guid.NewGuid().ToString("N") + ".tmp");
            var ownsTemp = false;
            try
            {
                using (var stream = new FileStream(tempPath, FileMode.CreateNew,
                    FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    ownsTemp = true;
                    using var memory = NetVips.Image.NewFromMemory(pixels, info.Width, info.Height,
                        4, Enums.BandFormat.Uchar);
                    using var image = memory.Copy(interpretation: Enums.Interpretation.Srgb);
                    using var nativeCancellation = cancellationToken.Register(
                        static state => ((NetVips.Image)state!).SetKill(true), image);
                    try
                    {
                        image.WriteToStream(stream, ".png", new VOption
                        {
                            { "compression", 6 },
                            { "palette", false },
                            { "keep", Enums.ForeignKeep.None }
                        });
                    }
                    catch (VipsException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }
                    stream.Flush(flushToDisk: true);
                }

                cancellationToken.ThrowIfCancellationRequested();
                // prepared still owns the stable source read guard here.
                var current = new FileInfo(source.SourcePath);
                if (!current.Exists || current.Length != source.FileSize
                    || current.LastWriteTimeUtc.Ticks != source.ModifiedAtUtcTicks)
                    throw new IOException("The source changed before the derivative was published.");
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, destination, overwrite: false);
                ownsTemp = false;
                return destination;
            }
            finally
            {
                if (ownsTemp)
                    File.Delete(tempPath);
            }
        }, cancellationToken).ConfigureAwait(false);
    }
}
