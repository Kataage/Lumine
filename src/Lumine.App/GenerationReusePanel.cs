using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Lumine.Core.GenerationMetadata;
using Lumine.Viewer;

namespace Lumine.App;

// Explicit demand-only commands inside the existing scrollable Information tab.
internal sealed class GenerationReusePanel : StackPanel
{
    private readonly CoreViewerRuntime _runtime;
    private readonly ComboBox _kind;
    private readonly Button _read, _copy, _save, _editingCopy, _openEditingFolder;
    private string? _publishedEditingCopy;
    private readonly TextBlock _status;
    private ViewerAsset? _asset;
    private GenerationReusePayload? _payload;
    private CancellationTokenSource? _operation;
    private long _version;

    internal Func<GenerationReusePayload, CancellationToken, Task<bool>>? ClipboardForSmoke { get; set; }
    internal Func<GenerationReusePayload, Task<string?>>? DestinationForSmoke { get; set; }
    internal Func<ViewerAsset, Task<string?>>? EditingDestinationForSmoke { get; set; }
    internal Func<DirectoryInfo, Task<bool>>? EditingFolderForSmoke { get; set; }
    internal bool EditingFolderEnabledForSmoke => _openEditingFolder.IsEnabled;
    internal Task? LastOperationForSmoke { get; private set; }
    internal string StatusForSmoke => _status.Text ?? "";
    internal bool CopyEnabledForSmoke => _copy.IsEnabled;
    internal bool SaveEnabledForSmoke => _save.IsEnabled;

    internal GenerationReusePanel(CoreViewerRuntime runtime)
    {
        _runtime = runtime;
        Spacing = LumineDesign.Space6;
        _kind = new ComboBox
        {
            ItemsSource = new[] { "ComfyUI ワークフロー (編集用)", "ComfyUI API グラフ (実行用)", "Forge 生成パラメーター", "Positive プロンプト（抽出）", "Negative プロンプト（抽出）" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(_kind, "再利用するデータ形式");
        _read = CreateButton("生成データを確認");
        _copy = CreateButton("生成データをコピー");
        _save = CreateButton("生成データを書き出す");
        _editingCopy = CreateButton("CLIP STUDIO用に画像を複製");
        _openEditingFolder = CreateButton("複製の保存先を開く");
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.MutedForeground };
        AutomationProperties.SetName(_status, "生成データの再利用状態");
        Children.Add(new TextBlock
        {
            Text = "画像内の原文や抽出プロンプトを再利用します。複数候補は自動選択しません。秘密情報・ローカルパスを含むことがあります。実行や送信は行いません。",
            TextWrapping = TextWrapping.Wrap, FontSize = LumineDesign.CaptionFontSize,
            Foreground = LumineDesign.MutedForeground
        });
        Children.Add(_kind);
        Children.Add(_read);
        Children.Add(_status);
        Children.Add(_copy);
        Children.Add(_save);
        Children.Add(new TextBlock
        {
            Text = "元画像を変更せず、PNG・JPEG・WebPを別ファイルに複製します。CLIP STUDIO PAINTで複製を開いて編集してください。",
            TextWrapping = TextWrapping.Wrap, FontSize = LumineDesign.CaptionFontSize,
            Foreground = LumineDesign.MutedForeground
        });
        Children.Add(_editingCopy);
        Children.Add(_openEditingFolder);
        _kind.SelectionChanged += (_, _) => ResetPayload();
        _read.Click += async (_, _) => await TrackAsync(ReadAsync());
        _copy.Click += async (_, _) => await TrackAsync(PublishAsync(false));
        _save.Click += async (_, _) => await TrackAsync(PublishAsync(true));
        _editingCopy.Click += async (_, _) => await TrackAsync(CopyEditingImageAsync());
        _openEditingFolder.Click += async (_, _) => await TrackAsync(OpenEditingFolderAsync());
        SetAsset(null);
    }

    private static Button CreateButton(string label)
    {
        var button = LumineDesign.ConfigureSecondaryButton(new Button
        {
            Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center
        });
        AutomationProperties.SetName(button, label);
        return button;
    }

    internal void SetAsset(ViewerAsset? asset)
    {
        _asset = asset;
        ResetPayload();
    }

    private void ResetPayload()
    {
        ++_version;
        _operation?.Cancel();
        // CTS is disposed by its operation, not by the replacement.
        _operation = null;
        _payload = null;
        _publishedEditingCopy = null;
        _status.Text = _asset is null ? "画像を選択してください。" : "形式を選び、生成データを確認してください。";
        RefreshControls();
    }

    private void RefreshControls()
    {
        bool idle = _operation is null && _asset is not null;
        _kind.IsEnabled = idle;
        _read.IsEnabled = idle && _kind.SelectedIndex is >= 0 and <= 4;
        _copy.IsEnabled = idle && _payload is not null;
        _save.IsEnabled = _copy.IsEnabled;
        _editingCopy.IsEnabled = idle && _asset is { } asset && GenerationReuseService.SupportsEditingCopy(asset.RelativePath);
        _openEditingFolder.IsEnabled = idle && _publishedEditingCopy is not null;
    }

    private async Task TrackAsync(Task task)
    {
        LastOperationForSmoke = task;
        await task;
    }

    private bool Current(long version, CancellationToken token) =>
        version == _version && !token.IsCancellationRequested && _asset is not null;

    private async Task ReadAsync()
    {
        if (!_read.IsEnabled || _asset is not { } asset) return;
        _payload = null;
        var kind = (GenerationReuseKind)_kind.SelectedIndex;
        await RunAsync(async (version, token) =>
        {
            var result = await _runtime.ReadGenerationReuseAsync(asset, kind, token);
            if (!Current(version, token)) return;
            _payload = result.Payload;
            _status.Text = result.Payload is { } p
                ? Describe(p)
                : Explain(result.Status);
        });
    }

    private async Task PublishAsync(bool save)
    {
        if (!_copy.IsEnabled || _asset is not { } asset || _payload is not { } payload) return;
        await RunAsync(async (version, token) =>
        {
            GenerationReuseActionResult result;
            if (save)
            {
                string? path = DestinationForSmoke is { } choose
                    ? await choose(payload) : await ChooseDestinationAsync(asset, payload);
                if (!Current(version, token)) return;
                if (path is null)
                {
                    _status.Text = "書き出しをキャンセルしました。";
                    return;
                }
                result = await _runtime.ExportGenerationReuseAsync(asset, payload, path, token);
            }
            else
            {
                result = await _runtime.CopyGenerationReuseAsync(asset, payload, async (p, t) =>
                {
                    // Check on the actual UI dispatcher before starting clipboard I/O.
                    return await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (!Current(version, t)) return false;
                        if (ClipboardForSmoke is { } hook) return await hook(p, t);
                        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                        if (clipboard is null) throw new InvalidOperationException("Clipboard unavailable.");
                        await clipboard.SetTextAsync(p.Text);
                        await clipboard.FlushAsync();
                        return true;
                    });
                }, token);
            }
            if (!Current(version, token)) return;
            _status.Text = result.Status == GenerationReuseActionStatus.Ready
                ? (IsPrompt(payload.Kind) ? "抽出プロンプト" : "原文") + (save ? "を書き出しました。" : "をコピーしました。")
                : Explain(result.Status);
            if (result.Status is GenerationReuseActionStatus.Stale or GenerationReuseActionStatus.Unavailable
                or GenerationReuseActionStatus.Invalid or GenerationReuseActionStatus.Ambiguous)
                _payload = null;
        });
    }

    private async Task CopyEditingImageAsync()
    {
        if (!_editingCopy.IsEnabled || _asset is not { } asset) return;
        _publishedEditingCopy = null;
        await RunAsync(async (version, token) =>
        {
            string? path = EditingDestinationForSmoke is { } choose
                ? await choose(asset) : await ChooseEditingDestinationAsync(asset);
            if (!Current(version, token)) return;
            if (path is null)
            {
                _status.Text = "画像の複製をキャンセルしました。";
                return;
            }
            var result = await _runtime.CopyEditingImageAsync(asset, path, token);
            if (!Current(version, token)) return;
            if (result.Status == GenerationReuseActionStatus.Ready)
            {
                _publishedEditingCopy = Path.GetFullPath(path);
                _status.Text = "複製を保存しました。保存先を開き、CLIP STUDIO PAINTで複製を開いてください。"
                    + "\n" + Path.GetFileName(_publishedEditingCopy);
            }
            else _status.Text = Explain(result.Status);
        });
    }

    private async Task OpenEditingFolderAsync()
    {
        if (!_openEditingFolder.IsEnabled || _publishedEditingCopy is not { } copy) return;
        await RunAsync(async (version, token) =>
        {
            var directory = await Task.Run(() =>
                GenerationReuseService.ResolveEditingCopyDirectory(copy), token);
            if (!Current(version, token)) return;
            if (directory is null)
            {
                _publishedEditingCopy = null;
                _status.Text = "複製の保存先を確認できません。画像を再度複製してください。";
                return;
            }
            // Only a directory is passed to the OS launcher. Never open
            // the original, an associated executable or a metadata URI.
            bool opened = EditingFolderForSmoke is { } hook
                ? await hook(directory)
                : TopLevel.GetTopLevel(this)?.Launcher is { } launcher &&
                    await launcher.LaunchDirectoryInfoAsync(directory);
            if (Current(version, token))
                _status.Text = opened
                    ? "保存先を開きました。CLIP STUDIO PAINTで「" + Path.GetFileName(copy) + "」を開いてください。"
                    : "保存先を開けませんでした。複製した画像は保存されています。";
        });
    }

    private async Task<string?> ChooseEditingDestinationAsync(ViewerAsset asset)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanSave) throw new InvalidOperationException("Save picker unavailable.");
        string ext = Path.GetExtension(asset.RelativePath);
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "編集用画像を複製 (上書き不可)",
            SuggestedFileName = Path.GetFileNameWithoutExtension(asset.RelativePath) + "-edit" + ext,
            DefaultExtension = ext.TrimStart('.'),
            FileTypeChoices = [new FilePickerFileType("元画像と同じ形式") { Patterns = ["*" + ext] }],
            ShowOverwritePrompt = true
        });
        if (file is null) return null;
        using (file)
            return file.TryGetLocalPath() ?? throw new InvalidOperationException("Local destination required.");
    }

    private async Task RunAsync(Func<long, CancellationToken, Task> work)
    {
        if (_operation is not null) return;
        var version = ++_version;
        using var cts = new CancellationTokenSource();
        _operation = cts;
        _status.Text = "確認しています…";
        RefreshControls();
        try { await work(version, cts.Token); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            // No private payload/path in diagnostics.
            if (Current(version, cts.Token))
                _status.Text = "処理できませんでした。もう一度お試しください。";
        }
        finally
        {
            if (ReferenceEquals(_operation, cts))
            {
                _operation = null;
                RefreshControls();
            }
        }
    }

    private async Task<string?> ChooseDestinationAsync(ViewerAsset asset, GenerationReusePayload payload)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanSave) throw new InvalidOperationException("Save picker unavailable.");
        string ext = payload.Kind is GenerationReuseKind.ComfyWorkflow or GenerationReuseKind.ComfyApiPrompt ? "json" : "txt";
        string suffix = payload.Kind switch
        {
            GenerationReuseKind.ComfyWorkflow => "-workflow",
            GenerationReuseKind.ComfyApiPrompt => "-api",
            GenerationReuseKind.PositivePrompt => "-positive",
            GenerationReuseKind.NegativePrompt => "-negative",
            _ => "-parameters"
        };
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "生成データの書き出し (上書き不可)",
            SuggestedFileName = Path.GetFileNameWithoutExtension(asset.RelativePath) + suffix + "." + ext,
            DefaultExtension = ext,
            FileTypeChoices = [new FilePickerFileType(ext == "json" ? "JSON ファイル" : "テキスト ファイル")
                { Patterns = ["*." + ext] }],
            ShowOverwritePrompt = true
        });
        if (file is null) return null;
        using (file)
        {
            return file.TryGetLocalPath() ?? throw new InvalidOperationException("Local destination required.");
        }
    }

    private static bool IsPrompt(GenerationReuseKind kind) =>
        kind is GenerationReuseKind.PositivePrompt or GenerationReuseKind.NegativePrompt;

    private static string Describe(GenerationReusePayload p)
    {
        string label = IsPrompt(p.Kind)
            ? "抽出プロンプト（生成時の実行は未確認）"
            : "原文を確認しました。";
        if (p.Partial) label += " 一部の生成情報が未確認です。";
        string node = p.Origin.NodeId is { } id ? " · ノード " + id : "";
        return label + $" {System.Text.Encoding.UTF8.GetByteCount(p.Text):N0} バイト · {p.Origin.Key}" + node;
    }

    private static string Explain(GenerationReuseActionStatus status) => status switch
    {
        GenerationReuseActionStatus.Busy => "別の解析が処理中です。もう一度確認してください。",
        GenerationReuseActionStatus.Missing => "この形式の生成情報はありません。",
        GenerationReuseActionStatus.Ambiguous => "複数または競合する生成情報があるため再利用できません。",
        GenerationReuseActionStatus.Invalid => "生成情報が破損しているか、形式を確認できません。",
        GenerationReuseActionStatus.Unsupported => "この形式には対応していません。",
        GenerationReuseActionStatus.Stale => "画像または生成情報が変更されました。再確認してください。",
        GenerationReuseActionStatus.Unavailable => "画像を安全に確認できません。再確認してください。",
        GenerationReuseActionStatus.SourceIoFailure => "画像を読み込めません。再確認してください。",
        GenerationReuseActionStatus.DestinationInvalid => "対応する拡張子のローカル保存先を指定してください。",
        GenerationReuseActionStatus.DestinationExists => "同名ファイルがあります。別の名前を指定してください。",
        GenerationReuseActionStatus.DestinationIoFailure => "保存先へ書き込めません。",
        _ => "処理できませんでした。"
    };
}
