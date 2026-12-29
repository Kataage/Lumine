using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Lumine.Library;

namespace Lumine.App;

// An explicitly opened, app-private dictionary manager. All disk work is
// off the UI thread via the store; no catalog writes or network requests.
internal sealed class TagDictionaryManagementPanel : StackPanel
{
    private readonly TagDictionaryStore _store;
    private readonly Window _owner;
    private readonly TextBox _name, _revision, _notice;
    private readonly TextBlock _file, _active, _previous, _pending, _status;
    private readonly Button _refresh, _pick, _prepare, _activate, _discard, _rollback, _cancel;
    private readonly CheckBox _acknowledge, _confirmRollback;
    private TagDictionaryState? _state;
    private string? _path;
    private CancellationTokenSource? _operation;
    private bool _stopped;
    internal Func<Task<string?>>? PickFileForSmoke { get; set; }
    internal Task LastOperationForSmoke { get; private set; } = Task.CompletedTask;

    internal TagDictionaryManagementPanel(TagDictionaryStore store, Window owner)
    {
        _store = store;
        _owner = owner;
        Spacing = 6;
        TextBlock Text(string text, string? name = null)
        {
            var control = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.Foreground };
            if (name is not null) AutomationProperties.SetName(control, name);
            return control;
        }
        Button Button(string label) => LumineDesign.ConfigureSecondaryButton(new Button { Content = label });
        TextBox Input(string label, int limit)
        {
            Children.Add(Text(label));
            var box = LumineDesign.ConfigureTextBox(new TextBox { MaxLength = limit, PlaceholderText = label });
            AutomationProperties.SetName(box, label);
            Children.Add(box);
            return box;
        }
        Children.Add(Text("ローカルのヘッダーなし UTF-8 CSV（タグ名,カテゴリ,件数,別名,日本語ラベル）を使用します。64 MiB まで。辞書の自動取得・再配布は行いません。データ利用条件を確認してください。"));
        _active = Text("", "有効な辞書");
        _previous = Text("", "以前の辞書");
        _pending = Text("", "未適用の辞書プレビュー");
        _status = Text("", "辞書管理状態");
        Children.Add(_active); Children.Add(_previous); Children.Add(_pending);
        _refresh = Button("辞書状態を更新");
        Children.Add(_refresh);
        _name = Input("辞書の出典名", 256);
        _revision = Input("辞書のリビジョン", 256);
        _notice = Input("辞書の利用条件・出典の注記", 2048);
        _pick = Button("ローカルCSVを選択");
        _file = Text("未選択", "選択した辞書CSV");
        _prepare = Button("辞書を検証・プレビュー");
        _acknowledge = LumineDesign.ConfigureCheckBox(new CheckBox
        { Content = "表示された出典・利用条件・SHA-256を確認し、この辞書を有効にする" });
        _activate = Button("確認した辞書を有効化");
        _discard = Button("未適用の辞書を破棄");
        _confirmRollback = LumineDesign.ConfigureCheckBox(new CheckBox
        { Content = "表示された以前の辞書に戻すことを確認する" });
        _rollback = Button("以前の辞書に戻す");
        _cancel = Button("辞書管理処理を中止");
        Children.Add(_pick); Children.Add(_file); Children.Add(_prepare);
        Children.Add(_acknowledge); Children.Add(_activate); Children.Add(_discard);
        Children.Add(_confirmRollback); Children.Add(_rollback); Children.Add(_cancel);
        Children.Add(_status);
        _refresh.Click += (_, _) => Launch(RefreshAsync);
        _pick.Click += (_, _) => Launch(PickAsync);
        _prepare.Click += (_, _) => Launch(PrepareAsync);
        _activate.Click += (_, _) => Launch(ActivateAsync);
        _discard.Click += (_, _) => Launch(DiscardAsync);
        _rollback.Click += (_, _) => Launch(RollbackAsync);
        _cancel.Click += (_, _) => _operation?.Cancel();
        foreach (var box in new[] { _name, _revision, _notice })
            box.TextChanged += (_, _) => UpdateButtons();
        _acknowledge.PropertyChanged += (_, e) => { if (e.Property == CheckBox.IsCheckedProperty) UpdateButtons(); };
        _confirmRollback.PropertyChanged += (_, e) => { if (e.Property == CheckBox.IsCheckedProperty) UpdateButtons(); };
        UpdateButtons();
    }

    internal void Start() => Launch(RefreshAsync);
    internal void Stop()
    {
        _stopped = true;
        _operation?.Cancel();
    }

    private void Launch(Func<CancellationToken, Task> work)
    {
        if (_stopped || _operation is not null) return;
        LastOperationForSmoke = RunAsync(work);
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        _status.Text = "処理しています…";
        UpdateButtons();
        try { await work(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_stopped) { ShowState(null); _status.Text = "中止しました。辞書状態を更新して確認してください。"; }
        }
        catch (Exception)
        {
            if (!_stopped) { ShowState(null); _status.Text = "処理できませんでした。CSV形式・利用条件・空き容量・別の辞書操作を確認し、辞書状態を更新してください。"; }
        }
        finally
        {
            _operation = null;
            if (!_stopped) UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        bool ready = !_stopped && _operation is null;
        bool canPrepare = ready && _state is { Pending: null };
        _refresh.IsEnabled = ready;
        _pick.IsEnabled = canPrepare;
        _name.IsEnabled = _revision.IsEnabled = _notice.IsEnabled = canPrepare;
        _prepare.IsEnabled = canPrepare && _path is not null &&
            !string.IsNullOrWhiteSpace(_name.Text) && !string.IsNullOrWhiteSpace(_revision.Text) &&
            !string.IsNullOrWhiteSpace(_notice.Text);
        bool hasPending = ready && _state?.Pending is not null;
        bool fresh = _state?.Pending is { } preview && preview.BaseId == _state.Active?.Id;
        _acknowledge.IsEnabled = hasPending && fresh;
        _activate.IsEnabled = hasPending && fresh && _acknowledge.IsChecked == true;
        _discard.IsEnabled = hasPending;
        _confirmRollback.IsEnabled = ready && _state is { Previous: not null, Pending: null };
        _rollback.IsEnabled = _confirmRollback.IsEnabled && _confirmRollback.IsChecked == true;
        _cancel.IsEnabled = !_stopped && _operation is not null;
    }

    private static string Describe(TagDictionarySnapshot? snapshot) => snapshot is null ? "なし" :
        $"{snapshot.Source.Name} / {snapshot.Source.Revision}\n" +
        $"申告された利用条件・注記: {snapshot.Source.Notice}\n" +
        $"SHA-256: {snapshot.Sha256}\nタグ {snapshot.TagCount:N0} / 検索語 {snapshot.TermCount:N0} / 競合する別名キー {snapshot.ReportedAliasConflictCount:N0}" +
        $" / 同一重複行の除外 {snapshot.DuplicateRowCount:N0} / 形式 v{snapshot.FormatVersion}";

    private void ShowState(TagDictionaryState? state)
    {
        _state = state;
        _acknowledge.IsChecked = false;
        _confirmRollback.IsChecked = false;
        _active.Text = "有効な辞書: " + (state is null ? "未確認" : Describe(state.Active));
        _previous.Text = "以前の辞書: " + (state is null ? "未確認" : Describe(state.Previous));
        _pending.Text = "未適用の辞書: " + (state is null ? "未確認" : Describe(state.Pending?.Snapshot));
        if (state?.Pending is { } preview && preview.BaseId != state.Active?.Id)
            _pending.Text += "\n有効な辞書が変更されたため、破棄して再検証してください。";
        UpdateButtons();
    }

    private async Task ReadStateAsync(string message, CancellationToken token)
    {
        var state = await _store.GetStateAsync(token);
        if (_stopped) return;
        ShowState(state);
        _status.Text = message;
    }

    private Task RefreshAsync(CancellationToken token) => ReadStateAsync(token: token, message: "辞書状態を確認しました。出典情報は申告値です。");

    private async Task PickAsync(CancellationToken token)
    {
        string? path;
        if (PickFileForSmoke is { } picker) path = await picker();
        else
        {
            var files = await _owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "辞書CSVを選択", AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("UTF-8 CSV") { Patterns = ["*.csv"] }]
            });
            try { path = files.Count == 1 ? files[0].TryGetLocalPath() : null; }
            finally { foreach (var file in files) file.Dispose(); }
        }
        token.ThrowIfCancellationRequested();
        if (_stopped) return;
        if (path is not null && string.Equals(Path.GetExtension(path), ".csv", StringComparison.OrdinalIgnoreCase))
        {
            _path = Path.GetFullPath(path);
            _file.Text = Path.GetFileName(_path);
            _status.Text = "CSVを選択しました。検証するまで読み込みません。";
        }
        else
        {
            _path = null;
            _file.Text = "未選択";
            _status.Text = "ローカルのCSVを選択してください。";
        }
    }

    // The store returns only after its publication point. A cancellation or
    // another instance acquiring the lease during the follow-up read must
    // not turn a committed operation into an apparent failure.
    private async Task RefreshAfterCommitAsync(string message)
    {
        if (_stopped) return;
        try { await ReadStateAsync(token: CancellationToken.None, message: message); }
        catch (Exception)
        {
            if (!_stopped) { ShowState(null); _status.Text = message + " 現在の状態は再確認してください。"; }
        }
    }

    private async Task PrepareAsync(CancellationToken token)
    {
        if (_state is not { Pending: null } expected || _path is null) return;
        var source = new TagDictionarySource(_name.Text ?? "", _revision.Text ?? "", _notice.Text ?? "");
        await _store.PrepareNewCsvAsync(_path, source, expected, token);
        await RefreshAfterCommitAsync("検証完了。まだ有効化していません。プレビューを確認してください。");
    }

    private async Task ActivateAsync(CancellationToken token)
    {
        if (_state?.Pending is not { } preview || _acknowledge.IsChecked != true || preview.BaseId != _state.Active?.Id) return;
        await _store.ActivateAsync(preview, token);
        await RefreshAfterCommitAsync("確認した辞書を有効化しました。");
    }

    private async Task DiscardAsync(CancellationToken token)
    {
        if (_state?.Pending is not { } preview) return;
        await _store.DiscardAsync(preview, token);
        await RefreshAfterCommitAsync("未適用の辞書を破棄しました。有効な辞書は変更していません。");
    }

    private async Task RollbackAsync(CancellationToken token)
    {
        if (_state is not { Previous: not null, Pending: null } expected || _confirmRollback.IsChecked != true) return;
        await _store.RollbackReviewedAsync(expected, token);
        await RefreshAfterCommitAsync("以前の辞書に戻しました。");
    }
}
