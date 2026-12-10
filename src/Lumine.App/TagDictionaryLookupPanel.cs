using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Lumine.Core.Tags;
using Lumine.Library;

namespace Lumine.App;

// An explicitly opened, bounded read-only lookup in one tag draft row.
// No automatic query on typing, construction, focus or library startup.
internal sealed class TagDictionaryLookupPanel : StackPanel
{
    private sealed record Mode(TagDictionaryMatch Match, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record Candidate(string Key, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly TagDictionaryStore _store;
    private readonly Action<string> _choose;
    private readonly TextBox _query;
    private readonly ComboBox _mode;
    private readonly Button _search, _use, _cancel;
    private readonly ListBox _results;
    private readonly TextBlock _status, _provenance;
    private CancellationTokenSource? _operation;
    private long _revision;
    private bool _stopped;

    internal TagDictionaryLookupPanel(TagDictionaryStore store, string initial, Action<string> choose,
        bool forManagedTagDraft = false)
    {
        _store = store;
        _choose = choose;
        Spacing = 5;
        TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
            Foreground = LumineDesign.Foreground };
        Button Button(string label) => LumineDesign.ConfigureSecondaryButton(new Button { Content = label });
        Children.Add(Text(forManagedTagDraft
            ? "辞書候補を選ぶとタグの入力欄に正式名を入れます。画像への付与・タグ作成は既存の追加操作で明示的に行ってください。"
            : "辞書は候補の確認用です。選択した正式タグ文字列だけを画像の付与タグ検索に使います。別名・翻訳の自動展開や画像への付与は行いません。"));
        _query = LumineDesign.ConfigureTextBox(new TextBox { Text = initial, MaxLength = 1024,
            PlaceholderText = "日本語または英語" });
        AutomationProperties.SetName(_query, "辞書検索語");
        Mode[] modes = [new(TagDictionaryMatch.Exact, "完全一致"),
            new(TagDictionaryMatch.Prefix, "前方一致"), new(TagDictionaryMatch.Contains, "部分一致")];
        _mode = LumineDesign.ConfigureComboBox(new ComboBox { ItemsSource = modes, SelectedIndex = 0 });
        AutomationProperties.SetName(_mode, "辞書一致方式");
        _search = Button("辞書を検索");
        _cancel = Button("辞書検索を中止");
        _cancel.IsEnabled = false;
        _status = Text("検索語を入力し、辞書を検索してください。");
        AutomationProperties.SetName(_status, "辞書検索状態");
        _provenance = Text("");
        AutomationProperties.SetName(_provenance, "辞書出典");
        // A default string ListBox presenter measures an unwrapped label:
        // in the actual narrow CI image the matching term was clipped on
        // the right. Keep one bounded, vertically scrolling list and give
        // the complete label a finite wrap width, including long Latin tags.
        _results = new ListBox
        {
            MaxHeight = 200, MinHeight = 48,
            ItemTemplate = new FuncDataTemplate<Candidate>((candidate, _) =>
                new TextBlock
                {
                    Text = candidate?.Label ?? "",
                    Foreground = LumineDesign.Foreground,
                    TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 0, 12, 0)
                })
        };
        // Avalonia 12.1.3 Fluent ListBoxItem uses these resources in its
        // actual content presenter. The default light accent yielded a
        // low-contrast selected row in the dark product. Scope the shared
        // product palette to this list only, not the global theme.
        _results.Resources["SystemControlHighlightListLowBrush"] = LumineDesign.InteractionHover;
        _results.Resources["SystemControlHighlightListMediumBrush"] = LumineDesign.InteractionPressed;
        _results.Resources["SystemControlHighlightListAccentLowBrush"] = LumineDesign.InteractionSelected;
        _results.Resources["SystemControlHighlightListAccentMediumBrush"] = LumineDesign.InteractionSelectedHover;
        _results.Resources["SystemControlHighlightListAccentHighBrush"] = LumineDesign.InteractionPressed;
        _results.Resources["SystemControlHighlightAltBaseHighBrush"] = LumineDesign.Foreground;
        // An outline distinguishes selection even without color perception
        // or keyboard focus; keep the framework's own focus/selection logic.
        _results.Styles.Add(new Style(s => s.OfType<ListBoxItem>().Class(":selected")
            .Template().OfType<ContentPresenter>().Name("PART_ContentPresenter"))
        {
            Setters =
            {
                new Setter(ContentPresenter.BorderBrushProperty, LumineDesign.Focus),
                new Setter(ContentPresenter.BorderThicknessProperty, new Thickness(1))
            }
        });
        ScrollViewer.SetHorizontalScrollBarVisibility(_results, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(_results, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_results, "辞書の正式タグ候補");
        _use = Button(forManagedTagDraft ? "選択した正式タグを入力欄に使用" : "選択した正式タグを条件に使用");
        _use.IsEnabled = false;
        Children.Add(_query);
        var actions = new WrapPanel();
        actions.Children.Add(_mode); actions.Children.Add(_search); actions.Children.Add(_cancel);
        Children.Add(actions); Children.Add(_status); Children.Add(_provenance);
        Children.Add(_results); Children.Add(_use);
        _query.TextChanging += (_, _) => Invalidate();
        _mode.SelectionChanged += (_, _) => Invalidate();
        _results.SelectionChanged += (_, _) => RefreshUse();
        _search.Click += async (_, _) => await SearchAsync();
        _cancel.Click += (_, _) => Invalidate();
        _use.Click += (_, _) =>
        {
            if (!_stopped && _operation is null && _results.SelectedItem is Candidate candidate &&
                candidate.Key.Length <= 128)
                _choose(candidate.Key);
        };
    }

    internal void FocusQuery() => _query.Focus();

    internal void Stop()
    {
        _stopped = true;
        Invalidate();
    }

    private void Invalidate()
    {
        ++_revision;
        _operation?.Cancel();
        _results.ItemsSource = Array.Empty<Candidate>();
        _provenance.Text = "";
        _status.Text = "検索語・方式を確認し、辞書を検索してください。";
        RefreshUse();
    }

    private void RefreshUse()
    {
        _use.IsEnabled = !_stopped && _operation is null &&
            _results.SelectedItem is Candidate c && c.Key.Length <= 128;
    }

    private async Task SearchAsync()
    {
        if (_stopped || _operation is not null || _mode.SelectedItem is not Mode mode) return;
        Invalidate();
        using var cancellation = new CancellationTokenSource();
        _operation = cancellation;
        long revision = _revision;
        _search.IsEnabled = false;
        _cancel.IsEnabled = true;
        _status.Text = "辞書を検索しています…";
        bool Current() => !_stopped && revision == _revision && !cancellation.IsCancellationRequested;
        try
        {
            var result = await _store.LookupAsync(_query.Text ?? "", mode.Match, cancellation.Token);
            if (!Current()) return;
            if (result.Snapshot is not { } snapshot)
            {
                _status.Text = "有効な辞書がありません。手動で付与タグ文字列を入力できます。";
                return;
            }
            _provenance.Text = $"出典（申告情報）: {snapshot.Source.Name} / {snapshot.Source.Revision}";
            var candidates = result.Hits.GroupBy(h => h.CanonicalKey, StringComparer.Ordinal)
                .Select(g =>
                {
                    var first = g.First();
                    var terms = g.Select(h => $"{Kind(h.Kind)}: {h.RawTerm}").Distinct(StringComparer.Ordinal);
                    string japanese = first.JapaneseLabel ?? (snapshot.FormatVersion == 2 ?
                        g.FirstOrDefault(h => h.Kind == TagDictionaryTermKind.JapaneseLabel)?.RawTerm ?? "旧形式（再取り込みで表示）" : "未収録");
                    string aliases = first.ReportedAliases is { Count: > 0 } list ? string.Join("、", list) :
                        snapshot.FormatVersion == 2 ? "旧形式（再取り込みで表示）" : "なし";
                    if (first.ReportedAliases is { } shown && first.ReportedAliasCount > shown.Count)
                        aliases += $"（ほか {first.ReportedAliasCount - shown.Count} 件）";
                    string display = $"{first.CanonicalKey} / {Category(first.Category)} / 日本語: {japanese}" +
                        $"\n申告別名: {aliases} / 投稿数: {first.PostCount:N0}\n一致: {string.Join("、", terms)}";
                    if (first.CanonicalKey.Length > 128) display += "（付与タグ検索の文字数上限を超過）";
                    return new Candidate(first.CanonicalKey, display);
                }).ToArray();
            _results.ItemsSource = candidates;
            _status.Text = candidates.Length == 0 ? "一致する候補はありません。" :
                $"{candidates.Length}件の正式タグ候補。候補を選んでから条件に使用してください。" +
                (result.Truncated ? " 一致語の上限に達しました。検索語を絞ってください。" : "");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (ArgumentException) { if (Current()) _status.Text = "検索語が無効です。"; }
        catch (Exception) { if (Current()) _status.Text = "辞書を読み込めません。更新中の場合は完了後に再試行してください。"; }
        finally
        {
            _operation = null;
            if (!_stopped)
            {
                _search.IsEnabled = true;
                _cancel.IsEnabled = false;
                RefreshUse();
            }
        }
    }

    private static string Kind(TagDictionaryTermKind kind) => kind switch
    {
        TagDictionaryTermKind.Canonical => "正式名",
        TagDictionaryTermKind.Alias => "申告別名",
        _ => "日本語ラベル"
    };
    private static string Category(int category) => category switch
    {
        0 => "一般", 1 => "作者", 3 => "作品", 4 => "キャラクター", 5 => "メタ", _ => "不明"
    };
}
