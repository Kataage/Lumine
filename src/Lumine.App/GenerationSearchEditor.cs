using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

// Dialog owns only a bounded draft. It cannot touch the repository or
// execute a search while the user is editing.
internal static class GenerationSearchEditor
{
    private sealed record Choice<T>(T Value, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class TermRow
    {
        internal required StackPanel Panel { get; init; }
        internal required ComboBox Field { get; init; }
        internal required ComboBox Match { get; init; }
        internal required TextBox Value { get; init; }
        internal required TextBox Role { get; init; }
        internal required CheckBox Exclude { get; init; }

        internal GenerationSearchTerm Read()
        {
            var field = Selected<GenerationSearchField>(Field);
            return new GenerationSearchTerm(field, Value.Text ?? string.Empty,
                Selected<GenerationSearchMatch>(Match),
                field is GenerationSearchField.Model or GenerationSearchField.Lora
                    && !string.IsNullOrEmpty(Role.Text) ? Role.Text : null,
                Exclude.IsChecked == true);
        }
    }

    private sealed class Group
    {
        internal required StackPanel Panel { get; init; }
        internal List<TermRow> Rows { get; } = [];
    }

    private static ComboBox Pick<T>(string label, Choice<T>[] choices, T selected)
    {
        var control = LumineDesign.ConfigureComboBox(new ComboBox
        {
            ItemsSource = choices,
            SelectedItem = choices.First(c => EqualityComparer<T>.Default.Equals(c.Value, selected)),
            HorizontalAlignment = HorizontalAlignment.Stretch
        });
        AutomationProperties.SetName(control, label);
        return control;
    }

    private static T Selected<T>(ComboBox box) => ((Choice<T>)box.SelectedItem!).Value;

    private static TextBlock Label(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.Foreground
    };

    private static Button Button(string text, bool primary = false)
    {
        var button = new Button { Content = text };
        return primary ? LumineDesign.ConfigurePrimaryButton(button) : LumineDesign.ConfigureSecondaryButton(button);
    }

    private static Choice<MetadataFamily?>[] Families() =>
    [
        new(null, "指定なし"), new(MetadataFamily.Unknown, "不明"),
        new(MetadataFamily.ComfyGraph, "ComfyUI"), new(MetadataFamily.A1111Compatible, "A1111互換"),
        new(MetadataFamily.NovelAi, "NovelAI"), new(MetadataFamily.Mixed, "混在")
    ];

    private static Choice<MetadataStatus?>[] Statuses() =>
    [
        new(null, "指定なし"), new(MetadataStatus.Missing, "解析済み・生成情報なし"),
        new(MetadataStatus.Recognized, "認識済み"), new(MetadataStatus.Partial, "一部認識"),
        new(MetadataStatus.Ambiguous, "曖昧"), new(MetadataStatus.Invalid, "不正"),
        new(MetadataStatus.Unsupported, "非対応")
    ];

    private static Choice<GenerationSearchCoverage?>[] Coverages() =>
    [
        new(null, "指定なし"), new(GenerationSearchCoverage.Current, "索引更新済み"),
        new(GenerationSearchCoverage.AwaitingMetadata, "解析待ち"),
        new(GenerationSearchCoverage.AwaitingProjection, "索引作成待ち"),
        new(GenerationSearchCoverage.ConflictingVersionOrIdentity, "版・識別情報の不一致"),
        new(GenerationSearchCoverage.DisabledLibrary, "無効なライブラリ"),
        new(GenerationSearchCoverage.UnsupportedFormat, "非対応画像形式")
    ];

    internal static string Summary(GenerationSearchSelection selection)
    {
        var parts = new List<string>();
        if (selection.Query is { } query)
        {
            int count = query.Alternatives.Sum(group => group.Count);
            if (count > 0) parts.Add($"{count}条件");
            if (query.Family is { } family) parts.Add(Families().First(c => c.Value == family).Label);
            if (query.Status is { } status) parts.Add(Statuses().First(c => c.Value == status).Label);
        }
        if (selection.Coverage is { } coverage) parts.Add(Coverages().First(c => c.Value == coverage).Label);
        return string.Join(" / ", parts);
    }

    internal static Window Create(Window owner, GenerationSearchSelection? applied)
    {
        var draft = GenerationSearchDraft.FromApplied(applied?.Query, applied?.Coverage);
        var dialog = CreativeArchiveDialogs.CreateDialog(owner, "生成メタデータ検索", 640, 760);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        var body = new StackPanel { Spacing = 8 };
        var groupsPanel = new StackPanel { Spacing = 12 };
        var groups = new List<Group>();
        var family = Pick("生成形式", Families(), draft.Family);
        var status = Pick("解析結果", Statuses(), draft.Status);
        var coverage = Pick("索引状態", Coverages(), draft.Coverage);
        var same = LumineDesign.ConfigureCheckBox(new CheckBox
        { Content = "同じ生成ステージ内で一致", IsChecked = draft.SameStage });
        var unassociated = LumineDesign.ConfigureCheckBox(new CheckBox
        { Content = "出力に関連付けられていない情報も含める", IsChecked = draft.IncludeUnassociated });
        var error = Label(string.Empty);
        error.Foreground = LumineDesign.Warning;
        AutomationProperties.SetName(error, "検索条件の入力エラー");
        error.IsVisible = false;

        // Validation belongs to the last submitted draft, not to the next
        // edited draft. Hide stale feedback on any meaningful edit; Apply
        // still validates the complete snapshot before publishing it.
        void ClearError()
        {
            error.Text = string.Empty;
            error.IsVisible = false;
        }
        void ShowError(string? message)
        {
            error.Text = message;
            error.IsVisible = !string.IsNullOrEmpty(message);
        }
        family.SelectionChanged += (_, _) => ClearError();
        status.SelectionChanged += (_, _) => ClearError();
        coverage.SelectionChanged += (_, _) => ClearError();
        same.PropertyChanged += (_, args) =>
        {
            if (args.Property == ToggleButton.IsCheckedProperty) ClearError();
        };
        unassociated.PropertyChanged += (_, args) =>
        {
            if (args.Property == ToggleButton.IsCheckedProperty) ClearError();
        };
        var addGroup = Button("OR グループを追加");

        int Total() => groups.Sum(group => group.Rows.Count);
        void RefreshLimits()
        {
            addGroup.IsEnabled = groups.Count < GenerationSearchDraft.MaxGroups
                && Total() < GenerationSearchDraft.MaxTerms;
        }

        void AddTerm(Group group, GenerationSearchTerm? initial)
        {
            if (Total() >= GenerationSearchDraft.MaxTerms) return;
            var panel = new StackPanel { Spacing = 4 };
            var field = Pick("検索項目", new Choice<GenerationSearchField>[]
            {
                new(GenerationSearchField.Positive, "Positive Prompt"),
                new(GenerationSearchField.Negative, "Negative Prompt"),
                new(GenerationSearchField.Model, "Model"),
                new(GenerationSearchField.Lora, "LoRA"),
                new(GenerationSearchField.Seed, "Seed")
            }, initial?.Field ?? GenerationSearchField.Positive);
            var match = Pick("一致方法", new Choice<GenerationSearchMatch>[]
            {
                new(GenerationSearchMatch.Exact, "完全一致"),
                new(GenerationSearchMatch.Contains, "部分一致")
            }, initial?.Match ?? GenerationSearchMatch.Contains);
            var value = LumineDesign.ConfigureTextBox(new TextBox
            {
                Text = initial?.Value ?? string.Empty, PlaceholderText = "検索値",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120
            });
            AutomationProperties.SetName(value, "検索値");
            var role = LumineDesign.ConfigureTextBox(new TextBox
            { Text = initial?.Role ?? string.Empty, PlaceholderText = "役割（任意）" });
            AutomationProperties.SetName(role, "Model・LoRAの役割");
            var exclude = LumineDesign.ConfigureCheckBox(new CheckBox
            { Content = "NOT（記録済みの不一致）", IsChecked = initial?.Exclude == true });
            var remove = Button("条件を削除");
            var row = new TermRow { Panel = panel, Field = field, Match = match,
                Value = value, Role = role, Exclude = exclude };
            void UpdateField()
            {
                var current = Selected<GenerationSearchField>(field);
                role.IsVisible = current is GenerationSearchField.Model or GenerationSearchField.Lora;
                if (current == GenerationSearchField.Seed)
                    match.SelectedIndex = 0;
                match.IsEnabled = current != GenerationSearchField.Seed;
            }
            field.SelectionChanged += (_, _) =>
            {
                UpdateField();
                ClearError();
            };
            match.SelectionChanged += (_, _) => ClearError();
            value.PropertyChanged += (_, args) =>
            {
                if (args.Property == TextBox.TextProperty) ClearError();
            };
            role.PropertyChanged += (_, args) =>
            {
                if (args.Property == TextBox.TextProperty) ClearError();
            };
            exclude.PropertyChanged += (_, args) =>
            {
                if (args.Property == ToggleButton.IsCheckedProperty) ClearError();
            };
            UpdateField();
            panel.Children.Add(field);
            panel.Children.Add(match);
            panel.Children.Add(value);
            panel.Children.Add(role);
            panel.Children.Add(exclude);
            panel.Children.Add(remove);
            group.Rows.Add(row);
            group.Panel.Children.Insert(group.Panel.Children.Count - 1, panel);
            remove.Click += (_, _) =>
            {
                group.Rows.Remove(row);
                group.Panel.Children.Remove(panel);
                if (group.Rows.Count == 0)
                {
                    groups.Remove(group);
                    groupsPanel.Children.Remove(group.Panel);
                }
                ClearError();
                RefreshLimits();
                addGroup.Focus();
            };
            ClearError();
            RefreshLimits();
        }

        void AddGroup(IReadOnlyList<GenerationSearchTerm>? terms)
        {
            if (groups.Count >= GenerationSearchDraft.MaxGroups || Total() >= GenerationSearchDraft.MaxTerms) return;
            var group = new Group { Panel = new StackPanel { Spacing = 8 } };
            var addTerm = Button("AND 条件を追加");
            group.Panel.Children.Add(Label("グループ内の条件をすべて満たす（グループ間はOR）"));
            group.Panel.Children.Add(addTerm);
            groups.Add(group);
            groupsPanel.Children.Add(group.Panel);
            addTerm.Click += (_, _) =>
            {
                if (Total() < GenerationSearchDraft.MaxTerms) AddTerm(group, null);
                else ShowError("条件は全体で16件までです。");
            };
            if (terms is null || terms.Count == 0) AddTerm(group, null);
            else foreach (var term in terms) AddTerm(group, term);
            RefreshLimits();
        }

        addGroup.Click += (_, _) => AddGroup(null);
        body.Children.Add(Label("生成情報の記録値を検索します。実際に実行された工程の証明ではありません。"));
        body.Children.Add(Label("検索条件（最大8グループ・16条件）"));
        body.Children.Add(groupsPanel);
        body.Children.Add(addGroup);
        body.Children.Add(same);
        body.Children.Add(unassociated);
        body.Children.Add(Label("生成形式"));
        body.Children.Add(family);
        body.Children.Add(Label("解析結果"));
        body.Children.Add(status);
        body.Children.Add(Label("索引状態"));
        body.Children.Add(coverage);
        body.Children.Add(Label("解析待ち・索引作成待ちは「生成情報なし」とは異なります。NOTは未確認の情報を一致扱いしません。"));
        foreach (var group in draft.Groups) AddGroup(group);
        RefreshLimits();
        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        root.Children.Add(scroll);
        var footer = new StackPanel { Spacing = 4 };
        footer.Children.Add(error);
        var actions = new WrapPanel { Orientation = Orientation.Horizontal };
        var clear = Button("生成条件を解除");
        var cancel = Button("キャンセル");
        var apply = Button("検索を適用", true);
        cancel.IsCancel = true;
        clear.Click += (_, _) => dialog.Close(new GenerationSearchSelection(null, null));
        cancel.Click += (_, _) => dialog.Close();
        apply.Click += (_, _) =>
        {
            var next = new GenerationSearchDraft(groups.Select(g =>
                    (IReadOnlyList<GenerationSearchTerm>)g.Rows.Select(r => r.Read()).ToArray()).ToArray(),
                same.IsChecked == true, unassociated.IsChecked == true,
                Selected<MetadataFamily?>(family), Selected<MetadataStatus?>(status),
                Selected<GenerationSearchCoverage?>(coverage));
            if (!next.TryBuild(out var selection, out var message))
            {
                ShowError(message);
                return;
            }
            dialog.Close(selection);
        };
        actions.Children.Add(clear);
        actions.Children.Add(cancel);
        actions.Children.Add(apply);
        footer.Children.Add(actions);
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);
        dialog.Content = root;
        dialog.Opened += (_, _) =>
        {
            if (groups.Count > 0) groups[0].Rows[0].Field.Focus();
            else addGroup.Focus();
        };
        return dialog;
    }
}
