using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Lumine.Image;

namespace Lumine.App;

internal sealed class ImageDerivativeDialog : Window, IAsyncDisposable
{
    private readonly ImageDerivativeKind _kind;
    private FullResolutionSource _source;
    private readonly long _maxDecodedBytes;
    private readonly Func<string, Task> _saveFolder;
    private readonly Func<CancellationToken, Task<bool>> _isCurrent;
    private readonly CancellationTokenSource _work = new();
    private readonly ScrollViewer _previewScroller = new();
    private readonly Canvas _canvas = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private readonly Avalonia.Controls.Image _image = new() { Stretch = Stretch.Fill, IsHitTestVisible = false };
    private readonly Border _dragOutline = new() { BorderBrush = LumineDesign.Focus, BorderThickness = new Thickness(2), IsHitTestVisible = false, IsVisible = false };
    private readonly StackPanel _controls = new() { Spacing = LumineDesign.Space12 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.MutedForeground };
    private readonly TextBlock _folderLabel = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = LumineDesign.MutedForeground };
    private readonly TextBlock _regionCount = new() { Foreground = LumineDesign.MutedForeground };
    private readonly TextBlock _dimensions = new() { Foreground = LumineDesign.MutedForeground };
    private readonly Button _save = LumineDesign.ConfigurePrimaryButton(new Button { Content = "新規保存", IsEnabled = false });
    private readonly Button _cancel = LumineDesign.ConfigureSecondaryButton(new Button { Content = "閉じる", IsCancel = true });
    private readonly List<ImagePixelRegion> _regions = [];
    private readonly List<Border> _outlines = [];
    private readonly NumericUpDown _x = Number(0, 0, 1, "範囲のX座標");
    private readonly NumericUpDown _y = Number(0, 0, 1, "範囲のY座標");
    private readonly NumericUpDown _w = Number(1, 1, 1, "範囲の幅");
    private readonly NumericUpDown _h = Number(1, 1, 1, "範囲の高さ");
    private readonly Slider _block = CreateMosaicBlockSlider();
    private int _blockSize = 32;
    private readonly NumericUpDown _blockNumber = Number(32, 2, 512, "モザイクの粗さ（ピクセル）");
    private readonly TextBlock _blockPreviewHint = new()
    {
        Text = "この粗さは縮小プレビューでは見えにくくなります。元の解像度で指定どおり保存します。",
        Foreground = LumineDesign.Warning,
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };
    private readonly TextBox _text = LumineDesign.ConfigureTextBox(new TextBox { PlaceholderText = "例：SAMPLE", MaxLength = 128 });
    private readonly ComboBox _color = LumineDesign.ConfigureComboBox(new ComboBox { ItemsSource = new[] { "白（黒い影）", "黒（白い影）" }, SelectedIndex = 0 });
    private readonly Slider _size = Slider(5, 100, 25, "透かしの大きさ");
    private readonly Slider _opacity = Slider(1, 100, 70, "透かしの不透明度");
    private readonly Slider _positionX = PositionSlider("透かしの横位置");
    private readonly Slider _positionY = PositionSlider("透かしの縦位置");
    private readonly TextBlock _logoLabel = new() { Text = "文字を使用中", TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.MutedForeground };
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(110) };
    private ImageDerivativeExporter.Preview? _preview;
    private DerivativeWatermarkRaster? _logo;
    private WriteableBitmap? _bitmap;
    private Compositor? _compositor;
    private DerivativeWatermarkRaster? _cachedWatermark;
    private (string Text, int Color, int Width, int Height, DerivativeWatermarkRaster? Logo) _cachedWatermarkKey;
    private Point? _dragStart;
    private IPointer? _dragPointer;
    private WatermarkDrag? _watermarkDrag;
    private sealed record WatermarkDrag(Point Origin, ImagePixelRegion Placement, double XPercent, double YPercent);
    private string? _folder;
    private bool _busy;
    private bool _closeRequested;
    private bool _allowClose;
    private bool _closing;
    private bool _disposed;
    private bool _syncingBlock;
    private bool _previewValid;
    private string? _savedPath;

    internal ImageDerivativeDialog(ImageDerivativeKind kind, FullResolutionSource source,
        string displayName, string? folder, long maxDecodedBytes, Func<string, Task> saveFolder,
        Func<CancellationToken, Task<bool>> isCurrent)
    {
        _kind = kind;
        _source = source;
        _folder = folder;
        _maxDecodedBytes = maxDecodedBytes;
        _saveFolder = saveFolder;
        _isCurrent = isCurrent;
        Title = kind == ImageDerivativeKind.Mosaic ? "モザイクをかけて新規保存" : "透かしを追加して新規保存";
        Icon = LumineDesign.CreateWindowIcon();
        Width = 1080; Height = 760; MinWidth = 720; MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = LumineDesign.Background;
        Foreground = LumineDesign.Foreground;
        FontFamily = LumineDesign.UiFont;

        AutomationProperties.SetName(_canvas, "書き出しプレビュー");
        AutomationProperties.SetName(_text, "透かしの文字");
        AutomationProperties.SetName(_color, "透かしの色");
        _canvas.Children.Add(_image);
        _canvas.Children.Add(_dragOutline);
        _canvas.PointerPressed += BeginDrag;
        _canvas.PointerMoved += MoveDrag;
        _canvas.PointerReleased += EndDrag;
        _canvas.PointerCaptureLost += (_, _) => ClearDrag(releaseCapture: false);
        _previewTimer.Tick += (_, _) => { _previewTimer.Stop(); RefreshPreview(); };
        _save.Click += async (_, _) => await SaveAsync();
        _cancel.Click += (_, _) => RequestClose();
        Closing += (_, e) =>
        {
            if (_allowClose) return;
            e.Cancel = true;
            RequestClose();
        };

        var heading = new StackPanel { Spacing = 4 };
        heading.Children.Add(new TextBlock { Text = Title, FontSize = LumineDesign.EmphasisFontSize, FontWeight = FontWeight.SemiBold });
        heading.Children.Add(new TextBlock { Text = displayName, Foreground = LumineDesign.MutedForeground, TextTrimming = TextTrimming.CharacterEllipsis });
        heading.Children.Add(_dimensions);
        var body = new Grid { ColumnDefinitions = new ColumnDefinitions("*,338") };
        _previewScroller.Content = new Border { Child = _canvas, Background = LumineDesign.Surface, Padding = new Thickness(12), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _previewScroller.HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        _previewScroller.VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto;
        _previewScroller.SizeChanged += (_, _) => ResizeCanvas();
        body.Children.Add(_previewScroller);
        // Keep controls clear of the overlay scrollbar at narrow widths.
        _controls.Margin = new Thickness(0, 0, 12, 0);
        var controlScroll = new ScrollViewer { Content = _controls, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        Grid.SetColumn(controlScroll, 1);
        controlScroll.Margin = new Thickness(16, 0, 0, 0);
        body.Children.Add(controlScroll);

        if (kind == ImageDerivativeKind.Mosaic) BuildMosaicControls();
        else BuildWatermarkControls();

        var chooseFolder = Secondary("出力先を選択…", "別の出力先フォルダーを選択");
        chooseFolder.Click += async (_, _) => await ChooseFolderAsync();
        _controls.Children.Add(new TextBlock
        {
            Text = "元画像は変更しません。新しいPNG（8ビットsRGB）として保存し、元のEXIF・生成情報・埋め込みプレビューは引き継ぎません。",
            TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.MutedForeground, FontSize = LumineDesign.CaptionFontSize
        });
        UpdateFolderLabel();
        _controls.IsEnabled = false;

        var actionBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        actionBar.Children.Add(_status);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(_cancel); actions.Children.Add(_save);
        Grid.SetColumn(actions, 1); actionBar.Children.Add(actions);
        var folderBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var folderDetails = new StackPanel { Spacing = 3 };
        folderDetails.Children.Add(new TextBlock { Text = "出力先（新規PNG）", FontWeight = FontWeight.SemiBold });
        folderDetails.Children.Add(_folderLabel);
        folderBar.Children.Add(folderDetails); Grid.SetColumn(chooseFolder, 1); folderBar.Children.Add(chooseFolder);
        var footer = new StackPanel { Spacing = 10 };
        footer.Children.Add(folderBar); footer.Children.Add(actionBar);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Margin = new Thickness(24) };
        layout.Children.Add(heading); Grid.SetRow(body, 1); body.Margin = new Thickness(0, 16, 0, 16); layout.Children.Add(body);
        Grid.SetRow(footer, 2); layout.Children.Add(footer);
        Content = layout;
    }

    internal async Task<string?> ShowAsync(Window owner)
    {
        try
        {
            // Start only after the actual modal is mounted. The explicit
            // task also works in mounted/headless and native window hosts.
            var modal = ProductDialogs.ShowWithFocusReturnAsync<string?>(owner, this);
            await InitializeAsync();
            return await modal;
        }
        finally { await DisposeAsync(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        if (_busy) throw new InvalidOperationException("Wait for the active derivative operation to finish.");
        _disposed = true;
        _previewTimer.Stop();
        _work.Cancel();
        _preview = null;
        _logo = null;
        _cachedWatermark = null;
        try { await ReleaseBitmapAsync(afterWindowClosed: !IsVisible); }
        finally { _work.Dispose(); GC.SuppressFinalize(this); }
    }

    private async Task ReleaseBitmapAsync(bool afterWindowClosed = false)
    {
        var bitmap = _bitmap;
        _image.Source = null;
        if (bitmap is null) return;
        if (!afterWindowClosed && _compositor is not null)
        {
            // Retire from an attached window before closing; never dispose
            // a bitmap while composition may be using its native storage.
            await _compositor.RequestCompositionBatchCommitAsync().Rendered;
        }
        _bitmap = null;
        bitmap.Dispose();
    }

    private async Task CloseAfterReleaseAsync(string? result)
    {
        if (_closing) return;
        _closing = true;
        _controls.IsEnabled = false;
        _save.IsEnabled = false;
        _cancel.IsEnabled = false;
        _previewTimer.Stop();
        try { await ReleaseBitmapAsync(); }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException)
        {
            // Retain the bitmap until the window target has closed if the
            // compositor cannot supply a retirement fence.
            System.Diagnostics.Trace.TraceError(exception.ToString());
        }
        finally
        {
            // A Rendered continuation may run during a render callback.
            // Closing a window synchronously there can reenter composition.
            Dispatcher.UIThread.Post(() =>
            {
                _allowClose = true;
                Close(result);
            }, DispatcherPriority.Background);
        }
    }

    private async Task InitializeAsync()
    {
        _busy = true;
        _status.Text = "元画像を確認しています…";
        try
        {
            if (!await _isCurrent(_work.Token))
                throw new IOException("The selected asset is stale.");
            _preview = await ImageDerivativeExporter.LoadPreviewAsync(_source, 1024, _maxDecodedBytes, _work.Token);
            _source = _source with { SourceIdentity = _preview.SourceIdentity };
            _dimensions.Text = $"元画像 {_preview.SourceWidth:N0} × {_preview.SourceHeight:N0} px　縮小プレビュー";
            ResizeCanvas();
            _bitmap = new WriteableBitmap(new PixelSize(_preview.Width, _preview.Height), new Vector(96, 96),
                PixelFormats.Rgba8888, AlphaFormat.Unpremul);
            _compositor = ElementComposition.GetElementVisual(_image)?.Compositor;
            _image.Source = _bitmap;
            _x.Maximum = _preview.SourceWidth - 1; _y.Maximum = _preview.SourceHeight - 1;
            _w.Maximum = _preview.SourceWidth; _h.Maximum = _preview.SourceHeight;
            _w.Value = Math.Max(1, _preview.SourceWidth / 4);
            _h.Value = Math.Max(1, _preview.SourceHeight / 4);
            _controls.IsEnabled = true;
            _status.Text = _kind == ImageDerivativeKind.Mosaic
                ? "画像をドラッグするか、座標を入力して範囲を追加してください。"
                : "文字を入力するか、透かし画像を選択してください。";
        }
        catch (OperationCanceledException) when (_work.IsCancellationRequested) { }
        catch (Exception exception) when (IsExportError(exception))
        {
            _status.Foreground = LumineDesign.Warning;
            _status.Text = DescribeError(exception);
        }
        finally
        {
            _busy = false;
            if (_closeRequested) await CloseAfterReleaseAsync(null);
            else RefreshPreview();
        }
    }

    private void BuildMosaicControls()
    {
        _controls.Children.Add(SectionTitle("マスク範囲"));
        _controls.Children.Add(new TextBlock { Text = "ドラッグして四角い範囲を指定。複数追加できます。数値入力は元画像の座標です。", TextWrapping = TextWrapping.Wrap });
        var numbers = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), RowDefinitions = new RowDefinitions("Auto,Auto"), ColumnSpacing = 8, RowSpacing = 8 };
        AddNumber(numbers, _x, "X", 0, 0); AddNumber(numbers, _y, "Y", 0, 1);
        AddNumber(numbers, _w, "幅", 1, 0); AddNumber(numbers, _h, "高さ", 1, 1);
        _controls.Children.Add(numbers);
        var add = Secondary("範囲を追加", "数値指定の範囲を追加");
        add.Click += (_, _) => AddNumericRegion();
        _controls.Children.Add(add); _controls.Children.Add(_regionCount);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var undo = Secondary("最後を取り消す", "最後のマスクを取り消す");
        undo.Click += (_, _) => { if (_regions.Count > 0) { _regions.RemoveAt(_regions.Count - 1); RefreshRegions(); } };
        var clear = Secondary("すべて解除", "すべてのマスクを解除");
        clear.Click += (_, _) => { _regions.Clear(); RefreshRegions(); };
        buttons.Children.Add(undo); buttons.Children.Add(clear); _controls.Children.Add(buttons);
        _controls.Children.Add(SectionTitle("モザイクの粗さ（元画像 px）"));
        var limits = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*") };
        var fine = new TextBlock { Text = "細かい", Foreground = LumineDesign.MutedForeground };
        var coarse = new TextBlock { Text = "粗い", Foreground = LumineDesign.MutedForeground, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetColumn(coarse, 1); limits.Children.Add(fine); limits.Children.Add(coarse);
        var strength = new StackPanel { Spacing = 4 };
        strength.Children.Add(limits);
        strength.Children.Add(_block);
        strength.Children.Add(_blockNumber);
        _controls.Children.Add(strength);
        AutomationProperties.SetName(_blockPreviewHint, "モザイクの縮小プレビュー注意");
        _controls.Children.Add(_blockPreviewHint);
        _controls.Children.Add(new TextBlock { Text = "大きいほど粗くなります。数値欄で2～512 pxを正確に指定できます。細かすぎるモザイクでは形が残ることがあります。", TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.MutedForeground });
        _block.ValueChanged += (_, _) => SyncBlock(true);
        _blockNumber.ValueChanged += (_, _) => SyncBlock(false);
        RefreshRegions();
    }

    private void BuildWatermarkControls()
    {
        _controls.Children.Add(SectionTitle("透かし"));
        _controls.Children.Add(new TextBlock { Text = "プレビューの透かしをドラッグして位置を調整できます。", TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.MutedForeground });
        _controls.Children.Add(_text); _controls.Children.Add(_color);
        var choose = Secondary("画像を選択…", "透かし画像を選択");
        choose.Click += async (_, _) => await ChooseLogoAsync();
        var useText = Secondary("文字へ戻す", "透かしを文字に変更");
        useText.Click += (_, _) => { _logo = null; _logoLabel.Text = "文字を使用中"; _text.IsEnabled = true; _color.IsEnabled = true; QueuePreview(); };
        _controls.Children.Add(choose); _controls.Children.Add(useText); _controls.Children.Add(_logoLabel);
        _controls.Children.Add(PercentControl("大きさ（画像幅に対する比率）", _size));
        _controls.Children.Add(PercentControl("不透明度", _opacity));
        _controls.Children.Add(PercentControl("横位置（左から右）", _positionX));
        _controls.Children.Add(PercentControl("縦位置（上から下）", _positionY));
        _text.TextChanged += (_, _) => QueuePreview();
        _color.SelectionChanged += (_, _) => QueuePreview();
        foreach (var slider in new[] { _size, _opacity, _positionX, _positionY })
            slider.ValueChanged += (_, _) => QueuePreview();
    }

    private void SyncBlock(bool fromSlider)
    {
        if (_syncingBlock) return;
        _syncingBlock = true;
        try
        {
            if (fromSlider)
            {
                _blockSize = BlockSizeFromPosition(_block.Value);
                _blockNumber.Value = _blockSize;
            }
            else if (_blockNumber.Value is { } value)
            {
                _blockSize = Math.Clamp((int)Math.Round(value), 2, 512);
                _block.Value = BlockPositionFromSize(_blockSize);
                _blockNumber.Value = _blockSize;
            }

            AutomationProperties.SetHelpText(_block, $"元画像のブロックサイズ {_blockSize} px。数値欄で正確に指定できます。");
        }
        finally { _syncingBlock = false; }
        UpdateBlockPreviewHint();
        QueuePreview();
    }

    // Allocate equal slider travel to each doubling, so common small
    // block sizes remain easy to select without sacrificing the exact
    // 2–512 source-pixel numeric control.
    internal static int BlockSizeFromPosition(double position) =>
        Math.Clamp((int)Math.Round(Math.Pow(2, 1 + Math.Clamp(position, 0, 8))), 2, 512);

    internal static double BlockPositionFromSize(int size) =>
        Math.Log2(Math.Clamp(size, 2, 512)) - 1;

    private void UpdateBlockPreviewHint()
    {
        if (_kind != ImageDerivativeKind.Mosaic) return;
        _blockPreviewHint.IsVisible = _preview is not null
            && Math.Round((double)_blockSize * _preview.Width / _preview.SourceWidth) < 2;
    }

    private void BeginDrag(object? sender, PointerPressedEventArgs e)
    {
        if (_preview is null || _busy || !e.GetCurrentPoint(_canvas).Properties.IsLeftButtonPressed) return;
        var point = e.GetPosition(_canvas);
        if (_kind == ImageDerivativeKind.Watermark)
        {
            if (!_previewValid || MakeWatermark(false) is not { } mark
                || !WatermarkCanvasRect(mark.Placement).Contains(point)) return;
            _watermarkDrag = new WatermarkDrag(point, mark.Placement, _positionX.Value, _positionY.Value);
            ShowWatermarkOutline(mark.Placement);
        }
        else
        {
            _dragStart = point;
        }
        _dragPointer = e.Pointer;
        e.Pointer.Capture(_canvas);
        e.Handled = true;
    }

    private void MoveDrag(object? sender, PointerEventArgs e)
    {
        if (_watermarkDrag is { } watermark)
        {
            MoveWatermark(watermark, e.GetPosition(_canvas));
            e.Handled = true;
            return;
        }
        if (_dragStart is not { } start) return;
        var end = e.GetPosition(_canvas);
        var left = Math.Clamp(Math.Min(start.X, end.X), 0, _canvas.Width);
        var top = Math.Clamp(Math.Min(start.Y, end.Y), 0, _canvas.Height);
        Canvas.SetLeft(_dragOutline, left); Canvas.SetTop(_dragOutline, top);
        _dragOutline.Width = Math.Max(0, Math.Clamp(Math.Max(start.X, end.X), 0, _canvas.Width) - left);
        _dragOutline.Height = Math.Max(0, Math.Clamp(Math.Max(start.Y, end.Y), 0, _canvas.Height) - top);
        _dragOutline.IsVisible = true;
    }

    private void EndDrag(object? sender, PointerReleasedEventArgs e)
    {
        if (_watermarkDrag is { } watermark)
        {
            MoveWatermark(watermark, e.GetPosition(_canvas));
            ClearDrag();
            e.Handled = true;
            return;
        }
        if (_dragStart is not { } start || _preview is null) return;
        var end = e.GetPosition(_canvas);
        ClearDrag();
        if (DerivativeExportLayout.FromDrag(start, end, _canvas.Width, _canvas.Height,
                _preview.SourceWidth, _preview.SourceHeight) is { } region)
            AddRegion(region);
        e.Handled = true;
    }

    private void MoveWatermark(WatermarkDrag drag, Point point)
    {
        if (_preview is null || _canvas.Width <= 0 || _canvas.Height <= 0) return;
        var travelX = (_preview.SourceWidth - drag.Placement.Width) * _canvas.Width / _preview.SourceWidth;
        var travelY = (_preview.SourceHeight - drag.Placement.Height) * _canvas.Height / _preview.SourceHeight;
        if (travelX > 0) _positionX.Value = Math.Clamp(drag.XPercent + (point.X - drag.Origin.X) * 100 / travelX, 0, 100);
        if (travelY > 0) _positionY.Value = Math.Clamp(drag.YPercent + (point.Y - drag.Origin.Y) * 100 / travelY, 0, 100);
        ShowWatermarkOutline(DerivativeExportLayout.Place(_preview.SourceWidth, _preview.SourceHeight,
            drag.Placement.Width, drag.Placement.Height, _positionX.Value, _positionY.Value));
    }

    private Rect WatermarkCanvasRect(ImagePixelRegion sourcePlacement)
    {
        if (_preview is null) return default;
        var mapped = DerivativeExportLayout.MapRegion(sourcePlacement, _preview.SourceWidth, _preview.SourceHeight,
            _preview.Width, _preview.Height);
        return new Rect(mapped.X * _canvas.Width / _preview.Width, mapped.Y * _canvas.Height / _preview.Height,
            mapped.Width * _canvas.Width / _preview.Width, mapped.Height * _canvas.Height / _preview.Height);
    }

    private void ShowWatermarkOutline(ImagePixelRegion placement)
    {
        var rect = WatermarkCanvasRect(placement);
        Canvas.SetLeft(_dragOutline, rect.X);
        Canvas.SetTop(_dragOutline, rect.Y);
        _dragOutline.Width = rect.Width;
        _dragOutline.Height = rect.Height;
        _dragOutline.IsVisible = true;
    }

    private void ClearDrag(bool releaseCapture = true)
    {
        var pointer = _dragPointer;
        _dragPointer = null;
        _dragStart = null;
        _watermarkDrag = null;
        _dragOutline.IsVisible = false;
        if (releaseCapture) pointer?.Capture(null);
    }

    private void AddNumericRegion()
    {
        if (_preview is null || _x.Value is not { } x || _y.Value is not { } y
            || _w.Value is not { } width || _h.Value is not { } height) return;
        AddRegion(new ImagePixelRegion((int)x, (int)y, (int)width, (int)height));
    }

    private void AddRegion(ImagePixelRegion region)
    {
        if (_preview is null || _busy) return;
        if (_regions.Count >= ImageDerivativePixels.MaximumMosaicRegions
            || region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0
            || (long)region.X + region.Width > _preview.SourceWidth
            || (long)region.Y + region.Height > _preview.SourceHeight)
        {
            _status.Foreground = LumineDesign.Warning;
            _status.Text = "範囲が画像の外にあるか、指定可能な数を超えています。";
            return;
        }
        _regions.Add(region);
        _status.Foreground = LumineDesign.MutedForeground;
        _status.Text = "選択範囲を追加しました。";
        RefreshRegions();
    }

    private void ResizeCanvas()
    {
        if (_preview is null) return;
        var width = _previewScroller.Bounds.Width > 24 ? _previewScroller.Bounds.Width - 24 : 690;
        var height = _previewScroller.Bounds.Height > 24 ? _previewScroller.Bounds.Height - 24 : 520;
        var scale = Math.Min(4, Math.Min(width / _preview.Width, height / _preview.Height));
        _canvas.Width = _image.Width = Math.Max(1, _preview.Width * scale);
        _canvas.Height = _image.Height = Math.Max(1, _preview.Height * scale);
        ClearDrag();
        DrawRegionOutlines();
    }

    private void RefreshRegions()
    {
        _regionCount.Text = $"指定した範囲：{_regions.Count} 個";
        DrawRegionOutlines();
        QueuePreview();
    }

    private void DrawRegionOutlines()
    {
        foreach (var outline in _outlines) _canvas.Children.Remove(outline);
        _outlines.Clear();
        if (_preview is not null)
        {
            foreach (var region in _regions)
            {
                var outline = new Border {
                    BorderBrush = LumineDesign.Focus, BorderThickness = new Thickness(1.5), IsHitTestVisible = false,
                    Width = region.Width * _canvas.Width / _preview.SourceWidth,
                    Height = region.Height * _canvas.Height / _preview.SourceHeight
                };
                Canvas.SetLeft(outline, region.X * _canvas.Width / _preview.SourceWidth);
                Canvas.SetTop(outline, region.Y * _canvas.Height / _preview.SourceHeight);
                _canvas.Children.Add(outline); _outlines.Add(outline);
            }
        }
    }

    private void QueuePreview()
    {
        _previewValid = false;
        UpdateSaveEnabled();
        if (_preview is null || _busy) return;
        _previewTimer.Stop(); _previewTimer.Start();
    }

    private (DerivativeWatermarkRaster Raster, ImagePixelRegion Placement, byte Opacity)? MakeWatermark(bool forPreview)
    {
        if (_preview is null || (_logo is null && string.IsNullOrWhiteSpace(_text.Text))) return null;
        var maxWidth = Math.Max(1, Math.Min(2048, (int)(_preview.SourceWidth * _size.Value / 100)));
        var maxHeight = Math.Max(1, Math.Min(2048, _preview.SourceHeight));
        // Reuse one bounded source-sized raster. Moving it or changing
        // opacity never repeats text shaping or raster resampling.
        var key = (_text.Text ?? string.Empty, _color.SelectedIndex, maxWidth, maxHeight, _logo);
        if (_cachedWatermark is null || _cachedWatermarkKey != key)
        {
            _cachedWatermark = _logo is not null
                ? DerivativeExportLayout.Fit(_logo, maxWidth, maxHeight)
                : DerivativeExportLayout.RenderText(_text.Text!, maxWidth, maxHeight, _color.SelectedIndex == 1);
            _cachedWatermarkKey = key;
        }
        var raster = _cachedWatermark;
        var placement = DerivativeExportLayout.Place(_preview.SourceWidth, _preview.SourceHeight,
            raster.Width, raster.Height, _positionX.Value, _positionY.Value);
        if (forPreview)
        {
            placement = DerivativeExportLayout.MapRegion(placement, _preview.SourceWidth, _preview.SourceHeight, _preview.Width, _preview.Height);
            raster = DerivativeExportLayout.Resize(raster, placement.Width, placement.Height);
        }
        return (raster, placement, (byte)Math.Round(255 * _opacity.Value / 100));
    }

    private void RefreshPreview()
    {
        if (_preview is null || _bitmap is null || _busy) return;
        _previewValid = false;
        try
        {
            var bytes = (byte[])_preview.Rgba.Clone();
            if (_kind == ImageDerivativeKind.Mosaic)
            {
                UpdateBlockPreviewHint();
                if (_regions.Count > 0)
                {
                    var regions = _regions.Select(r => DerivativeExportLayout.MapRegion(r,
                        _preview.SourceWidth, _preview.SourceHeight, _preview.Width, _preview.Height)).ToArray();
                    var block = (int)Math.Round((double)_blockSize * _preview.Width / _preview.SourceWidth);
                    // A source block smaller than two preview pixels is
                    // below preview resolution. Do not exaggerate it.
                    if (block >= 2)
                        ImageDerivativePixels.ApplyMosaic(bytes, _preview.Width, _preview.Height, regions, Math.Min(block, 512));
                    _previewValid = true;
                }
            }
            else if (MakeWatermark(true) is { } mark)
            {
                ImageDerivativePixels.ApplyWatermark(bytes, _preview.Width, _preview.Height, mark.Raster.Rgba, mark.Placement, mark.Opacity);
                _previewValid = true;
            }
            using (var frame = _bitmap.Lock())
                for (var row = 0; row < _preview.Height; row++)
                    Marshal.Copy(bytes, row * _preview.Width * 4, IntPtr.Add(frame.Address, row * frame.RowBytes), _preview.Width * 4);
            _image.InvalidateVisual();
        }
        catch (Exception exception) when (IsExportError(exception))
        {
            _status.Foreground = LumineDesign.Warning;
            _status.Text = DescribeError(exception);
        }
        UpdateSaveEnabled();
    }

    // The file picker and the mounted smoke exercise this same path.
    internal async Task LoadLogoAsync(string path, CancellationToken token = default)
    {
        var info = new FileInfo(path);
        var input = new FullResolutionSource(info.FullName, info.Length, info.LastWriteTimeUtc.Ticks);
        var preview = await ImageDerivativeExporter.LoadPreviewAsync(input, 2048,
            ImageDerivativeExporter.MaxWatermarkRgbaBytes, token);
        _logo = new DerivativeWatermarkRaster(preview.Width, preview.Height, preview.Rgba);
        _logoLabel.Text = info.Name; _text.IsEnabled = false; _color.IsEnabled = false;
        QueuePreview();
    }

    private async Task ChooseLogoAsync()
    {
        if (_busy) return;
        _busy = true; _controls.IsEnabled = false; UpdateSaveEnabled();
        try
        {
            var selected = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "透かし画像を選択", AllowMultiple = false,
                FileTypeFilter = [FilePickerFileTypes.ImageAll]
            });
            if (selected.Count == 0) return;
            await LoadLogoAsync(selected[0].Path.LocalPath, _work.Token);
        }
        catch (OperationCanceledException) when (_work.IsCancellationRequested) { }
        catch (Exception exception) when (IsExportError(exception))
        {
            _status.Foreground = LumineDesign.Warning; _status.Text = DescribeError(exception);
        }
        finally
        {
            _busy = false; _controls.IsEnabled = true;
            if (_closeRequested) await CloseAfterReleaseAsync(null); else RefreshPreview();
        }
    }

    private async Task ChooseFolderAsync()
    {
        if (_busy) return;
        _busy = true; _controls.IsEnabled = false; UpdateSaveEnabled();
        try
        {
            var selected = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "新規画像の出力先を選択", AllowMultiple = false
            });
            if (selected.Count == 0 || _closeRequested) return;
            var path = selected[0].Path.LocalPath;
            if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path))
                throw new DirectoryNotFoundException("The selected folder does not exist.");
            await _saveFolder(path);
            _folder = path;
            UpdateFolderLabel();
        }
        catch (Exception exception) when (IsExportError(exception))
        {
            _status.Foreground = LumineDesign.Warning; _status.Text = DescribeError(exception);
        }
        finally
        {
            _busy = false; _controls.IsEnabled = true;
            if (_closeRequested) await CloseAfterReleaseAsync(null); else RefreshPreview();
        }
    }

    private async Task SaveAsync()
    {
        if (_busy || _closing || !_previewValid || _folder is null || _preview is null) return;
        _previewTimer.Stop();
        _busy = true; _controls.IsEnabled = false; UpdateSaveEnabled();
        _cancel.Content = "キャンセル";
        _status.Foreground = LumineDesign.MutedForeground;
        _status.Text = "元の解像度で処理して保存しています…";
        try
        {
            if (!await _isCurrent(_work.Token))
                throw new IOException("The selected asset is stale.");
            var destination = DerivativeExportLayout.NewDestination(_source.SourcePath, _folder, _kind);
            string result;
            if (_kind == ImageDerivativeKind.Mosaic)
            {
                result = await ImageDerivativeExporter.ExportMosaicAsync(_source, destination, _regions,
                    _blockSize, _maxDecodedBytes, _work.Token);
            }
            else
            {
                var mark = MakeWatermark(false) ?? throw new InvalidOperationException("A watermark is required.");
                result = await ImageDerivativeExporter.ExportWatermarkAsync(_source, destination, mark.Placement,
                    mark.Raster.Rgba, mark.Opacity, _maxDecodedBytes, _work.Token);
            }
            _savedPath = result;
        }
        catch (OperationCanceledException) when (_work.IsCancellationRequested) { }
        catch (Exception exception) when (IsExportError(exception))
        {
            _status.Foreground = LumineDesign.Warning;
            _status.Text = DescribeError(exception);
        }
        finally
        {
            _busy = false; _controls.IsEnabled = true; _cancel.Content = "閉じる";
            if (_savedPath is not null || _closeRequested) await CloseAfterReleaseAsync(_savedPath);
            else UpdateSaveEnabled();
        }
    }

    private void RequestClose()
    {
        if (_closing) return;
        if (_busy)
        {
            _closeRequested = true; _work.Cancel(); _status.Text = "処理を中止しています…";
        }
        else _ = CloseAfterReleaseAsync(null);
    }

    private void UpdateFolderLabel()
    {
        _folderLabel.Text = _folder is not null && Directory.Exists(_folder) ? _folder : "未設定、または利用できないフォルダー";
        ToolTip.SetTip(_folderLabel, _folder ?? "出力先を選択してください。");
    }

    private void UpdateSaveEnabled() =>
        _save.IsEnabled = !_busy && _previewValid && _folder is not null && Directory.Exists(_folder);

    private static bool IsExportError(Exception exception) => exception is IOException or UnauthorizedAccessException
        or ArgumentException or InvalidOperationException or NotSupportedException or NetVips.VipsException;

    private static string DescribeError(Exception exception) => exception switch
    {
        FullResolutionBudgetExceededException => "画像が現在の処理メモリ上限を超えています。元画像は変更されていません。",
        NotSupportedException => "この画像形式、複数フレーム画像、またはビット深度は現在の書き出しに対応していません。",
        DirectoryNotFoundException => "出力先フォルダーを確認してください。",
        UnauthorizedAccessException => "出力先へのアクセスを確認してください。",
        _ => "処理できませんでした。画像が変更されていないか、出力先や指定範囲を確認してください。既存ファイルは上書きしていません。"
    };

    private static TextBlock SectionTitle(string value) => new() { Text = value, FontWeight = FontWeight.SemiBold, Foreground = LumineDesign.Foreground };
    private static Button Secondary(string label, string accessible)
    {
        var button = LumineDesign.ConfigureSecondaryButton(new Button { Content = label });
        AutomationProperties.SetName(button, accessible); return button;
    }
    private static NumericUpDown Number(decimal value, decimal min, decimal max, string accessible)
    {
        var control = new NumericUpDown { Value = value, Minimum = min, Maximum = max, Increment = 1, FormatString = "0" };
        AutomationProperties.SetName(control, accessible); return control;
    }
    private static Slider CreateMosaicBlockSlider()
    {
        var slider = new Slider
        {
            Minimum = 0, Maximum = 8, Value = BlockPositionFromSize(32),
            SmallChange = 0.125, LargeChange = 1, TickFrequency = 0.125
        };
        AutomationProperties.SetName(slider, "モザイクの粗さ");
        AutomationProperties.SetHelpText(slider, "元画像のブロックサイズ 32 px。数値欄で正確に指定できます。");
        return slider;
    }

    private static Slider PositionSlider(string accessible)
    {
        var slider = Slider(0, 100, 95, accessible);
        slider.TickFrequency = 0.1;
        slider.SmallChange = 1;
        slider.LargeChange = 10;
        return slider;
    }

    private static Slider Slider(double min, double max, double value, string accessible)
    {
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, TickFrequency = 1, IsSnapToTickEnabled = true };
        AutomationProperties.SetName(slider, accessible); return slider;
    }
    private static void AddNumber(Grid grid, NumericUpDown number, string label, int row, int col)
    {
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = label }); panel.Children.Add(number);
        Grid.SetRow(panel, row); Grid.SetColumn(panel, col); grid.Children.Add(panel);
    }
    private static StackPanel PercentControl(string title, Slider slider)
    {
        var value = new TextBlock { Text = $"{slider.Value:0.#}%" };
        slider.ValueChanged += (_, _) => value.Text = $"{slider.Value:0.#}%";
        var panel = new StackPanel { Spacing = 4 };
        panel.Children.Add(SectionTitle(title)); panel.Children.Add(slider); panel.Children.Add(value); return panel;
    }
}
