using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Lumine.Image;

namespace Lumine.App;

internal sealed record DerivativeWatermarkRaster(int Width, int Height, byte[] Rgba);

internal static class DerivativeExportLayout
{
    internal static ImagePixelRegion? FromDrag(
        Point a, Point b, double canvasWidth, double canvasHeight, int width, int height)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0 || width <= 0 || height <= 0
            || Math.Abs(a.X - b.X) < 2 || Math.Abs(a.Y - b.Y) < 2)
            return null;
        var left = (int)Math.Floor(Math.Clamp(Math.Min(a.X, b.X) / canvasWidth, 0, 1) * width);
        var top = (int)Math.Floor(Math.Clamp(Math.Min(a.Y, b.Y) / canvasHeight, 0, 1) * height);
        var right = (int)Math.Ceiling(Math.Clamp(Math.Max(a.X, b.X) / canvasWidth, 0, 1) * width);
        var bottom = (int)Math.Ceiling(Math.Clamp(Math.Max(a.Y, b.Y) / canvasHeight, 0, 1) * height);
        return right > left && bottom > top
            ? new ImagePixelRegion(left, top, right - left, bottom - top) : null;
    }

    internal static ImagePixelRegion MapRegion(ImagePixelRegion region,
        int sourceWidth, int sourceHeight, int width, int height)
    {
        var x = (int)((long)region.X * width / sourceWidth);
        var y = (int)((long)region.Y * height / sourceHeight);
        var right = (int)Math.Min(width, ((long)(region.X + region.Width) * width + sourceWidth - 1) / sourceWidth);
        var bottom = (int)Math.Min(height, ((long)(region.Y + region.Height) * height + sourceHeight - 1) / sourceHeight);
        return new ImagePixelRegion(x, y, Math.Max(1, right - x), Math.Max(1, bottom - y));
    }

    internal static ImagePixelRegion Place(int width, int height, int overlayWidth, int overlayHeight,
        double xPercent, double yPercent)
    {
        if (overlayWidth <= 0 || overlayHeight <= 0 || overlayWidth > width || overlayHeight > height)
            throw new ArgumentException("Watermark is larger than the source image.");
        return new ImagePixelRegion(
            (int)Math.Round((width - overlayWidth) * Math.Clamp(xPercent, 0, 100) / 100),
            (int)Math.Round((height - overlayHeight) * Math.Clamp(yPercent, 0, 100) / 100),
            overlayWidth, overlayHeight);
    }

    internal static string NewDestination(string source, string folder, ImageDerivativeKind kind)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new DirectoryNotFoundException("The selected output folder does not exist.");
        var stem = Path.GetFileNameWithoutExtension(source);
        var suffix = kind == ImageDerivativeKind.Mosaic ? "-mosaic" : "-watermark";
        for (var i = 1; i <= 10000; i++)
        {
            var name = stem + suffix + (i == 1 ? string.Empty : "-" + i.ToString(CultureInfo.InvariantCulture)) + ".png";
            var candidate = Path.Combine(folder, name);
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new IOException("No available output file name.");
    }

    // Alpha-aware bilinear sampling, including transparent edge pixels. Output
    // is straight RGBA and bounded by the caller's watermark/preview dimensions.
    internal static DerivativeWatermarkRaster Resize(DerivativeWatermarkRaster input, int width, int height)
    {
        if (input.Width == width && input.Height == height) return input;
        var bytes = new byte[checked(width * height * 4)];
        for (var y = 0; y < height; y++)
        {
            var sy = Math.Clamp((y + .5) * input.Height / height - .5, 0, input.Height - 1);
            var y0 = (int)sy;
            var y1 = Math.Min(y0 + 1, input.Height - 1);
            var fy = sy - y0;
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Clamp((x + .5) * input.Width / width - .5, 0, input.Width - 1);
                var x0 = (int)sx;
                var x1 = Math.Min(x0 + 1, input.Width - 1);
                var fx = sx - x0;
                var a = (y0 * input.Width + x0) * 4;
                var b = (y0 * input.Width + x1) * 4;
                var c = (y1 * input.Width + x0) * 4;
                var d = (y1 * input.Width + x1) * 4;
                double wa = (1 - fx) * (1 - fy) * input.Rgba[a + 3];
                double wb = fx * (1 - fy) * input.Rgba[b + 3];
                double wc = (1 - fx) * fy * input.Rgba[c + 3];
                double wd = fx * fy * input.Rgba[d + 3];
                var alpha = wa + wb + wc + wd;
                var target = (y * width + x) * 4;
                bytes[target + 3] = (byte)Math.Clamp(Math.Round(alpha), 0, 255);
                if (alpha <= 0 || bytes[target + 3] == 0) continue;
                for (var ch = 0; ch < 3; ch++)
                    bytes[target + ch] = (byte)Math.Clamp(Math.Round(
                        (input.Rgba[a + ch] * wa + input.Rgba[b + ch] * wb +
                         input.Rgba[c + ch] * wc + input.Rgba[d + ch] * wd) / alpha), 0, 255);
            }
        }
        return new DerivativeWatermarkRaster(width, height, bytes);
    }

    internal static DerivativeWatermarkRaster Fit(DerivativeWatermarkRaster raster, int maxWidth, int maxHeight)
    {
        var scale = Math.Min((double)maxWidth / raster.Width, (double)maxHeight / raster.Height);
        return Resize(raster, Math.Max(1, (int)Math.Floor(raster.Width * scale)),
            Math.Max(1, (int)Math.Floor(raster.Height * scale)));
    }

    internal static DerivativeWatermarkRaster RenderText(string text, int maxWidth, int maxHeight, bool dark)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 128)
            throw new ArgumentException("Enter one to 128 characters.");
        var font = new Typeface(LumineDesign.UiFont, weight: FontWeight.SemiBold);
        var brush = dark ? Brushes.Black : Brushes.White;
        var shadow = dark ? Brushes.White : Brushes.Black;
        FormattedText Create(double size, IBrush color) =>
            new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, font, size, color);
        var measured = Create(48, brush);
        var fontSize = Math.Clamp(48 * Math.Min(maxWidth / Math.Max(1, measured.Width + 8),
            maxHeight / Math.Max(1, measured.Height + 8)), 1, 512);
        var formatted = Create(fontSize, brush);
        var offset = Math.Max(1, fontSize * .025);
        var width = Math.Max(1, (int)Math.Ceiling(formatted.Width + offset * 4));
        var height = Math.Max(1, (int)Math.Ceiling(formatted.Height + offset * 4));
        // Render the actual text with transparent surroundings and a subtle
        // contrasting edge, then fit without clipping to the source bounds.
        using var render = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
        using (var dc = render.CreateDrawingContext())
        {
            dc.DrawText(Create(fontSize, shadow), new Point(offset * 2.5, offset * 2.5));
            dc.DrawText(formatted, new Point(offset * 2, offset * 2));
        }
        using var transfer = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        var bytes = new byte[checked(width * height * 4)];
        using (var frame = transfer.Lock())
        {
            render.CopyPixels(frame);
            for (var row = 0; row < height; row++)
                Marshal.Copy(IntPtr.Add(frame.Address, row * frame.RowBytes), bytes, row * width * 4, width * 4);
        }
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var alpha = bytes[i + 3];
            var red = bytes[i + 2];
            var green = bytes[i + 1];
            var blue = bytes[i];
            bytes[i] = Unpremul(red, alpha);
            bytes[i + 1] = Unpremul(green, alpha);
            bytes[i + 2] = Unpremul(blue, alpha);
        }
        return Fit(new DerivativeWatermarkRaster(width, height, bytes), maxWidth, maxHeight);
    }

    private static byte Unpremul(byte channel, byte alpha) =>
        alpha == 0 ? (byte)0 : (byte)Math.Min(255, (channel * 255 + alpha / 2) / alpha);
}
