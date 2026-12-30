namespace Lumine.Image;

/// <summary>A rectangle in oriented, full-resolution image pixels.</summary>
public readonly record struct ImagePixelRegion(int X, int Y, int Width, int Height)
{
    internal void Validate(int imageWidth, int imageHeight)
    {
        if (X < 0 || Y < 0 || Width <= 0 || Height <= 0
            || (long)X + Width > imageWidth
            || (long)Y + Height > imageHeight)
        {
            throw new ArgumentException("The selected region must be inside the oriented image.");
        }
    }
}

/// <summary>Pixel-only operations. RGBA is straight-alpha sRGB, not premultiplied.</summary>
public static class ImageDerivativePixels
{
    public const int MinimumMosaicBlockSize = 2;
    public const int MaximumMosaicBlockSize = 512;
    public const int MaximumMosaicRegions = 256;

    public static void ApplyMosaic(
        Span<byte> rgba, int width, int height,
        IReadOnlyList<ImagePixelRegion> regions, int blockSize,
        CancellationToken cancellationToken = default)
    {
        ValidateBuffer(rgba.Length, width, height);
        ArgumentNullException.ThrowIfNull(regions);
        if (regions.Count is < 1 or > MaximumMosaicRegions)
            throw new ArgumentOutOfRangeException(nameof(regions));
        if (blockSize is < MinimumMosaicBlockSize or > MaximumMosaicBlockSize)
            throw new ArgumentOutOfRangeException(nameof(blockSize));

        // Validate the complete request before mutating any pixels.
        foreach (var region in regions)
            region.Validate(width, height);

        foreach (var region in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bottom = region.Y + region.Height;
            var right = region.X + region.Width;
            for (var y = region.Y; y < bottom; y += Math.Min(blockSize, bottom - y))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var blockHeight = Math.Min(blockSize, bottom - y);
                for (var x = region.X; x < right; x += Math.Min(blockSize, right - x))
                {
                    var blockWidth = Math.Min(blockSize, right - x);
                    // Premultiply while averaging, then return straight RGBA.
                    // Hidden RGB in completely transparent input never leaks.
                    long red = 0, green = 0, blue = 0, alpha = 0;
                    for (var row = y; row < y + blockHeight; row++)
                    {
                        var offset = checked((row * width + x) * 4);
                        for (var col = 0; col < blockWidth; col++, offset += 4)
                        {
                            var a = rgba[offset + 3];
                            alpha += a;
                            red += rgba[offset] * a;
                            green += rgba[offset + 1] * a;
                            blue += rgba[offset + 2] * a;
                        }
                    }
                    var count = blockWidth * blockHeight;
                    var averageAlpha = (byte)((alpha + count / 2) / count);
                    var averageRed = averageAlpha == 0 ? (byte)0 : (byte)((red + alpha / 2) / alpha);
                    var averageGreen = averageAlpha == 0 ? (byte)0 : (byte)((green + alpha / 2) / alpha);
                    var averageBlue = averageAlpha == 0 ? (byte)0 : (byte)((blue + alpha / 2) / alpha);
                    for (var row = y; row < y + blockHeight; row++)
                    {
                        var offset = checked((row * width + x) * 4);
                        for (var col = 0; col < blockWidth; col++, offset += 4)
                        {
                            rgba[offset] = averageRed;
                            rgba[offset + 1] = averageGreen;
                            rgba[offset + 2] = averageBlue;
                            rgba[offset + 3] = averageAlpha;
                        }
                    }
                }
            }
        }
    }

    public static void ApplyWatermark(
        Span<byte> rgba, int width, int height,
        ReadOnlySpan<byte> overlayRgba, ImagePixelRegion placement, byte opacity,
        CancellationToken cancellationToken = default)
    {
        ValidateBuffer(rgba.Length, width, height);
        placement.Validate(width, height);
        ValidateBuffer(overlayRgba.Length, placement.Width, placement.Height);
        if (rgba.Overlaps(overlayRgba))
            throw new ArgumentException("The watermark must not alias the destination pixels.", nameof(overlayRgba));

        // Integer source-over, rounded at the end of each channel. The
        // fixed-point denominator preserves partially transparent images.
        for (var y = 0; y < placement.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = checked(((placement.Y + y) * width + placement.X) * 4);
            var source = checked(y * placement.Width * 4);
            for (var x = 0; x < placement.Width; x++, target += 4, source += 4)
            {
                var sourceAlpha = (overlayRgba[source + 3] * opacity + 127) / 255;
                if (sourceAlpha == 0)
                    continue;
                var destinationAlpha = rgba[target + 3];
                var denominator = sourceAlpha * 255 + destinationAlpha * (255 - sourceAlpha);
                for (var channel = 0; channel < 3; channel++)
                {
                    var numerator = overlayRgba[source + channel] * sourceAlpha * 255
                        + rgba[target + channel] * destinationAlpha * (255 - sourceAlpha);
                    rgba[target + channel] = (byte)((numerator + denominator / 2) / denominator);
                }
                rgba[target + 3] = (byte)((denominator + 127) / 255);
            }
        }
    }

    private static void ValidateBuffer(int length, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > int.MaxValue / 4
            || length != (long)width * height * 4)
            throw new ArgumentException("The RGBA buffer does not match its dimensions.");
    }
}
