using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Image;
using NetVips;

internal static class ImageDerivativeDialogSmoke
{
    internal static async Task RunAsync(string root, string? visualOutputDirectory)
    {
        var previous = 0.0;
        for (var block = 2; block <= 512; block++)
        {
            var position = ImageDerivativeDialog.BlockPositionFromSize(block);
            Require(ImageDerivativeDialog.BlockSizeFromPosition(position) == block
                && position >= previous, "Mosaic slider lost an exact source-pixel size or monotonicity.");
            previous = position;
        }
        Require(ImageDerivativeDialog.BlockSizeFromPosition(0) == 2
            && ImageDerivativeDialog.BlockSizeFromPosition(8) == 512
            && ImageDerivativeDialog.BlockPositionFromSize(32) == 4,
            "Mosaic slider endpoints or fine adjustment balance changed.");

        var folder = Directory.CreateDirectory(Path.Combine(root, "derivative-dialog")).FullName;
        var mosaicFolder = Directory.CreateDirectory(Path.Combine(folder, "mosaic")).FullName;
        var watermarkFolder = Directory.CreateDirectory(Path.Combine(folder, "watermark")).FullName;
        var sourcePath = Path.Combine(folder, "source.png");
        const int width = 160, height = 120;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 4;
            pixels[i] = (byte)(x % 256);
            pixels[i + 1] = (byte)(y % 256);
            pixels[i + 2] = 100;
            pixels[i + 3] = 255;
        }
        using (var memory = NetVips.Image.NewFromMemory(pixels, width, height, 4, Enums.BandFormat.Uchar))
        using (var image = memory.Copy(interpretation: Enums.Interpretation.Srgb))
            image.Pngsave(sourcePath);
        var original = await File.ReadAllBytesAsync(sourcePath);
        var info = new FileInfo(sourcePath);
        var source = new FullResolutionSource(sourcePath, info.Length, info.LastWriteTimeUtc.Ticks);
        var owner = new Window { Width = 800, Height = 600 };
        owner.Show();
        try
        {
            var mosaic = new ImageDerivativeDialog(ImageDerivativeKind.Mosaic, source, "source.png",
                mosaicFolder, 16 * 1024 * 1024, _ => Task.CompletedTask, _ => Task.FromResult(true));
            var result = mosaic.ShowAsync(owner);
            MountForTest(mosaic);
            await WaitAsync(() => mosaic.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Any(i => i.Source is not null),
                () => "Mosaic dialog: " + mosaic.ClientSize + " visible=" + mosaic.IsVisible + " " +
                    string.Join(" | ", mosaic.GetVisualDescendants().OfType<Control>().Select(x =>
                        x.GetType().Name + ":" + x.Bounds + ":" + (x is TextBlock t ? t.Text : ""))));
            Numeric(mosaic, "範囲のX座標").Value = 10;
            Numeric(mosaic, "範囲のY座標").Value = 12;
            Numeric(mosaic, "範囲の幅").Value = 12;
            Numeric(mosaic, "範囲の高さ").Value = 12;
            var strength = mosaic.GetVisualDescendants().OfType<Slider>()
                .Single(x => AutomationProperties.GetName(x) == "モザイクの粗さ");
            var exactStrength = Numeric(mosaic, "モザイクの粗さ（ピクセル）");
            strength.Value = ImageDerivativeDialog.BlockPositionFromSize(16);
            Require(exactStrength.Value == 16, "Mosaic slider did not update the exact pixel size.");
            exactStrength.Value = 4;
            Require(Math.Abs(strength.Value - ImageDerivativeDialog.BlockPositionFromSize(4)) < 0.0001,
                "Mosaic exact pixel size did not update slider position.");
            FindButton(mosaic, "数値指定の範囲を追加").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await WaitAsync(() => Save(mosaic).IsEnabled);
            // The drag path must use real mounted canvas coordinates.
            var canvas = mosaic.GetVisualDescendants().OfType<Canvas>()
                .Single(x => AutomationProperties.GetName(x) == "書き出しプレビュー");
            var start = canvas.TranslatePoint(new Point(40 * canvas.Width / width, 40 * canvas.Height / height), mosaic)
                ?? throw new InvalidOperationException("Preview canvas is not mounted.");
            var end = canvas.TranslatePoint(new Point(56 * canvas.Width / width, 56 * canvas.Height / height), mosaic)
                ?? throw new InvalidOperationException("Preview canvas is not mounted.");
            mosaic.MouseDown(start, MouseButton.Left);
            mosaic.MouseMove(end);
            mosaic.MouseUp(end, MouseButton.Left);
            await WaitAsync(() => Save(mosaic).IsEnabled);
            Capture(mosaic, visualOutputDirectory, "derivative-mosaic.png");
            Save(mosaic).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var exported = await AwaitDialogAsync(result);
            Require(exported is not null && Path.GetDirectoryName(exported) == mosaicFolder,
                "Mosaic did not use its configured destination.");
            using (var image = NetVips.Image.NewFromFile(exported!))
            {
                var output = image.WriteToMemory<byte>();
                Require(output[(12 * width + 10) * 4] == 12, "Mosaic numeric region/block did not reach export.");
                Require(output[(40 * width + 40) * 4] == 42, "Mosaic drag did not reach export.");
                Require(output[0] == pixels[0] && output[1] == pixels[1], "Mosaic changed outside source.");
            }

            var largePath = Path.Combine(folder, "large-preview.png");
            using (var largeImage = NetVips.Image.Black(2048, 1024, bands: 3))
                largeImage.Pngsave(largePath);
            var largeInfo = new FileInfo(largePath);
            var large = new ImageDerivativeDialog(ImageDerivativeKind.Mosaic,
                new FullResolutionSource(largePath, largeInfo.Length, largeInfo.LastWriteTimeUtc.Ticks),
                "large-preview.png", mosaicFolder, 16 * 1024 * 1024, _ => Task.CompletedTask, _ => Task.FromResult(true));
            var largeResult = large.ShowAsync(owner);
            MountForTest(large);
            await WaitAsync(() => large.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Any(i => i.Source is not null));
            Numeric(large, "モザイクの粗さ（ピクセル）").Value = 2;
            var hint = large.GetVisualDescendants().OfType<TextBlock>()
                .Single(x => AutomationProperties.GetName(x) == "モザイクの縮小プレビュー注意");
            Require(hint.IsVisible, "Fine mosaic below preview resolution did not disclose the limitation.");
            Numeric(large, "モザイクの粗さ（ピクセル）").Value = 16;
            Require(!hint.IsVisible, "Representable mosaic strength retained a misleading preview warning.");
            large.GetVisualDescendants().OfType<Button>()
                .Single(x => x.Content is string text && text == "閉じる").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Require(await AwaitDialogAsync(largeResult) is null, "Closing preview unexpectedly exported a file.");

            var watermark = new ImageDerivativeDialog(ImageDerivativeKind.Watermark, source, "source.png",
                watermarkFolder, 16 * 1024 * 1024, _ => Task.CompletedTask, _ => Task.FromResult(true));
            var watermarkResult = watermark.ShowAsync(owner);
            MountForTest(watermark);
            await WaitAsync(() => watermark.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Any(i => i.Source is not null));
            watermark.GetVisualDescendants().OfType<TextBox>()
                .Single(x => AutomationProperties.GetName(x) == "透かしの文字").Text = "SAMPLE";
            await WaitAsync(() => Save(watermark).IsEnabled);
            Capture(watermark, visualOutputDirectory, "derivative-watermark.png");
            Save(watermark).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var textPath = await AwaitDialogAsync(watermarkResult);
            Require(textPath is not null && Path.GetDirectoryName(textPath) == watermarkFolder,
                "Text watermark did not use its configured destination.");
            using (var image = NetVips.Image.NewFromFile(textPath!))
            {
                var output = image.WriteToMemory<byte>();
                Require(!output.SequenceEqual(pixels), "Rendered text watermark made no change.");
                Require(output.AsSpan(0, 4).SequenceEqual(pixels.AsSpan(0, 4)), "Watermark changed outside the overlay.");
            }

            var imageMark = new ImageDerivativeDialog(ImageDerivativeKind.Watermark, source, "source.png",
                watermarkFolder, 16 * 1024 * 1024, _ => Task.CompletedTask, _ => Task.FromResult(true));
            var imageResult = imageMark.ShowAsync(owner);
            MountForTest(imageMark);
            await WaitAsync(() => imageMark.GetVisualDescendants().OfType<Avalonia.Controls.Image>().Any(i => i.Source is not null));
            await imageMark.LoadLogoAsync(sourcePath);
            await WaitAsync(() => Save(imageMark).IsEnabled);
            var markCanvas = imageMark.GetVisualDescendants().OfType<Canvas>()
                .Single(x => AutomationProperties.GetName(x) == "書き出しプレビュー");
            var positionX = imageMark.GetVisualDescendants().OfType<Slider>()
                .Single(x => AutomationProperties.GetName(x) == "透かしの横位置");
            var positionY = imageMark.GetVisualDescendants().OfType<Slider>()
                .Single(x => AutomationProperties.GetName(x) == "透かしの縦位置");
            var logo = DerivativeExportLayout.Fit(new DerivativeWatermarkRaster(width, height, pixels), 40, height);
            var initial = DerivativeExportLayout.Place(width, height, logo.Width, logo.Height, positionX.Value, positionY.Value);
            var outside = markCanvas.TranslatePoint(new Point(2, 2), imageMark)
                ?? throw new InvalidOperationException("Watermark preview is not mounted.");
            imageMark.MouseDown(outside, MouseButton.Left);
            imageMark.MouseMove(outside + new Vector(10, 10));
            imageMark.MouseUp(outside + new Vector(10, 10), MouseButton.Left);
            Require(positionX.Value == 95 && positionY.Value == 95, "Outside drag moved the watermark.");

            var markStart = markCanvas.TranslatePoint(new Point(
                (initial.X + initial.Width / 2.0) * markCanvas.Width / width,
                (initial.Y + initial.Height / 2.0) * markCanvas.Height / height), imageMark)
                ?? throw new InvalidOperationException("Watermark preview is not mounted.");
            var markEnd = markStart + new Vector(-0.45 * (width - logo.Width) * markCanvas.Width / width,
                -0.45 * (height - logo.Height) * markCanvas.Height / height);
            imageMark.MouseDown(markStart, MouseButton.Left);
            imageMark.MouseMove(markEnd);
            imageMark.MouseUp(markEnd, MouseButton.Left);
            Require(Math.Abs(positionX.Value - 50) < 0.2 && Math.Abs(positionY.Value - 50) < 0.2,
                "Direct watermark drag did not update both precise position sliders.");
            await WaitAsync(() => Save(imageMark).IsEnabled);
            var expectedImage = (byte[])pixels.Clone();
            var finalPlacement = DerivativeExportLayout.Place(width, height, logo.Width, logo.Height,
                positionX.Value, positionY.Value);
            ImageDerivativePixels.ApplyWatermark(expectedImage, width, height, logo.Rgba, finalPlacement, (byte)Math.Round(255 * 70.0 / 100));
            Save(imageMark).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var logoPath = await AwaitDialogAsync(imageResult);
            Require(logoPath is not null && logoPath != textPath && Path.GetDirectoryName(logoPath) == watermarkFolder,
                "Image watermark overwrote text watermark or used the wrong destination.");
            using (var image = NetVips.Image.NewFromFile(logoPath!))
            {
                var output = image.WriteToMemory<byte>();
                Require(!output.SequenceEqual(pixels), "Image watermark made no change.");
                Require(output.SequenceEqual(expectedImage), "Dragged watermark export differs from exact source position / opacity.");
            }
            var after = await File.ReadAllBytesAsync(sourcePath);
            Require(original.SequenceEqual(after), "Dialog changed the original image.");
            Console.WriteLine("[derivative-dialog] PASS actual mounted mask and watermark drag, numeric mask, strength, text/image watermark, independent destinations, collision-safe save");
        }
        finally { owner.Close(); }
    }

    // The headless platform does not emit every native initial resize/layout
    // notification on every OS. Arrange the actual shown modal at its own
    // ClientSize for this interaction test, never in the product.
    private static void MountForTest(Window window)
    {
        if (OperatingSystem.IsWindows()) return;
        Dispatcher.UIThread.RunJobs();
        window.Measure(window.ClientSize);
        window.Arrange(new Rect(window.ClientSize));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Capture(Window window, string? directory, string name)
    {
        if (directory is null) return;
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("Derivative dialog raster was unavailable.");
        frame.Save(Path.Combine(directory, name), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }

    private static NumericUpDown Numeric(Window w, string name) => w.GetVisualDescendants().OfType<NumericUpDown>()
        .Single(x => AutomationProperties.GetName(x) == name);
    private static Button FindButton(Window w, string name) => w.GetVisualDescendants().OfType<Button>()
        .Single(x => AutomationProperties.GetName(x) == name);
    private static Button Save(Window w) => w.GetVisualDescendants().OfType<Button>()
        .Single(x => x.Content is string s && s == "新規保存");

    private static async Task WaitAsync(Func<bool> condition, Func<string>? debug = null)
    {
        for (var i = 0; i < 500; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(10);
        }
        throw new InvalidOperationException("Derivative dialog did not reach expected state. " + debug?.Invoke());
    }

    private static async Task<string?> AwaitDialogAsync(Task<string?> task)
    {
        await WaitAsync(() => task.IsCompleted);
        return await task;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
