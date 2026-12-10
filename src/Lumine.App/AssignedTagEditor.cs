using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Library;

namespace Lumine.App;

// Null selection = cancel, nonnull selection with null query = explicit clear.
// No repository writes or live queries while editing a draft.
internal sealed record AssignedTagSelection(AssignedTagQuery? Query);

internal static class AssignedTagEditor
{
    private sealed record Choice(AssignedTagMatch Match, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed record Row(StackPanel Panel, TextBox Value, ComboBox Match, CheckBox Exclude)
    {
        internal AssignedTagTerm Read() => new(Value.Text ?? "", ((Choice)Match.SelectedItem!).Match,
            Exclude.IsChecked == true);
    }

    private sealed class Group(StackPanel panel, StackPanel rows, Button add)
    {
        internal StackPanel Panel { get; } = panel;
        internal StackPanel Rows { get; } = rows;
        internal Button Add { get; } = add;
        internal List<Row> Terms { get; } = [];
    }

    internal static bool Equivalent(AssignedTagQuery? left, AssignedTagQuery? right)
    {
        if (left is null || right is null) return left is null && right is null;
        return left.Alternatives.Count == right.Alternatives.Count &&
            left.Alternatives.Zip(right.Alternatives).All(pair => pair.First.SequenceEqual(pair.Second));
    }

    internal static string Summary(AssignedTagQuery? query) => query is null ? "指定なし" :
        $"{query.Alternatives.Sum(g => g.Count)}条件 / {query.Alternatives.Count}グループ";

    internal static Window Create(Window owner, AssignedTagQuery? applied, TagDictionaryStore? dictionary = null)
    {
        var dialog = CreativeArchiveDialogs.CreateDialog(owner, "タグ複合検索", 620, 680);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        var body = new StackPanel { Spacing = 8 };
        var groupsPanel = new StackPanel { Spacing = 12 };
        var groups = new List<Group>();
        TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap,
            Foreground = LumineDesign.Foreground };
        Button Button(string label, bool primary = false)
        {
            var button = new Button { Content = label };
            AutomationProperties.SetName(button, label);
            return primary ? LumineDesign.ConfigurePrimaryButton(button) :
                LumineDesign.ConfigureSecondaryButton(button);
        }

        body.Children.Add(Text("画像に付与されたタグだけを検索します。辞書の翻訳や生成プロンプトは自動で一致させません。"));
        body.Children.Add(Text("グループ内は AND、グループ間は OR。NOT は指定タグを持たない画像を含みます。空欄は入力エラーです。"));
        body.Children.Add(groupsPanel);
        var addGroup = Button("タグ OR グループを追加");
        body.Children.Add(addGroup);
        var error = Text("");
        error.Foreground = LumineDesign.Warning;
        error.IsVisible = false;
        AutomationProperties.SetName(error, "タグ検索条件の入力エラー");

        TagDictionaryLookupPanel? activeLookup = null;
        StackPanel? lookupOwner = null;
        void CloseLookup()
        {
            if (activeLookup is { } current)
            {
                current.Stop();
                lookupOwner?.Children.Remove(current);
            }
            activeLookup = null;
            lookupOwner = null;
        }
        TagDictionaryManagementPanel? management = null;
        void CloseManagement()
        {
            if (management is not { } current) return;
            current.Stop();
            body.Children.Remove(current);
            management = null;
        }
        if (dictionary is not null)
        {
            var manage = Button("辞書の管理…");
            body.Children.Insert(2, manage);
            manage.Click += (_, _) =>
            {
                if (management is not null) { CloseManagement(); return; }
                CloseLookup();
                management = new TagDictionaryManagementPanel(dictionary, dialog);
                body.Children.Insert(3, management);
                management.Start();
            };
        }
        dialog.Closing += (_, _) => { CloseLookup(); CloseManagement(); };

        int Total() => groups.Sum(g => g.Terms.Count);
        void Changed()
        {
            error.Text = "";
            error.IsVisible = false;
            addGroup.IsEnabled = groups.Count < AssignedTagQuery.MaxGroups && Total() < AssignedTagQuery.MaxTerms;
            foreach (var group in groups) group.Add.IsEnabled = Total() < AssignedTagQuery.MaxTerms;
        }

        void AddTerm(Group group, AssignedTagTerm? initial)
        {
            if (Total() >= AssignedTagQuery.MaxTerms) return;
            var panel = new StackPanel { Spacing = 4 };
            var value = LumineDesign.ConfigureTextBox(new TextBox
            {
                Text = initial?.Value ?? "", MaxLength = 128, PlaceholderText = "付与タグの文字列"
            });
            AutomationProperties.SetName(value, "付与タグ検索値");
            Choice[] choices = [new(AssignedTagMatch.Exact, "完全一致"), new(AssignedTagMatch.Contains, "部分一致")];
            var match = LumineDesign.ConfigureComboBox(new ComboBox
            {
                ItemsSource = choices, SelectedItem = choices.First(c => c.Match == (initial?.Match ?? AssignedTagMatch.Exact))
            });
            AutomationProperties.SetName(match, "付与タグ一致方式");
            var exclude = LumineDesign.ConfigureCheckBox(new CheckBox
            {
                Content = "NOT（除外）", IsChecked = initial?.Exclude == true
            });
            AutomationProperties.SetName(exclude, "付与タグ除外");
            var remove = Button("タグ条件を削除");
            var actions = new WrapPanel();
            actions.Children.Add(match); actions.Children.Add(exclude); actions.Children.Add(remove);
            panel.Children.Add(Text("AND 条件"));
            panel.Children.Add(value); panel.Children.Add(actions);
            if (dictionary is not null)
            {
                var lookup = Button("辞書でタグを調べる…");
                actions.Children.Add(lookup);
                lookup.Click += (_, _) =>
                {
                    CloseManagement();
                    bool same = ReferenceEquals(lookupOwner, panel);
                    CloseLookup();
                    if (same) return;
                    var picker = new TagDictionaryLookupPanel(dictionary, value.Text ?? "", canonical =>
                    {
                        // Explicit choice edits the draft only. Do not assign tags,
                        // rewrite source evidence, or expand the saved literal later.
                        value.Text = canonical;
                        match.SelectedIndex = 0;
                        CloseLookup();
                        value.Focus();
                    });
                    activeLookup = picker;
                    lookupOwner = panel;
                    panel.Children.Add(picker);
                    picker.FocusQuery();
                };
            }
            var row = new Row(panel, value, match, exclude);
            group.Terms.Add(row); group.Rows.Children.Add(panel);
            // TextChanged is deferred until rendering. Clear stale validation at the actual edit.
            value.TextChanging += (_, _) => Changed();
            match.SelectionChanged += (_, _) => Changed();
            exclude.PropertyChanged += (_, e) => { if (e.Property == CheckBox.IsCheckedProperty) Changed(); };
            remove.Click += (_, _) =>
            {
                if (ReferenceEquals(lookupOwner, panel)) CloseLookup();
                group.Terms.Remove(row);
                group.Rows.Children.Remove(panel);
                if (group.Terms.Count == 0)
                {
                    groups.Remove(group);
                    groupsPanel.Children.Remove(group.Panel);
                    addGroup.Focus();
                }
                else group.Add.Focus();
                Changed();
            };
            Changed();
        }

        void AddGroup(IReadOnlyList<AssignedTagTerm>? initial)
        {
            if (groups.Count >= AssignedTagQuery.MaxGroups || Total() >= AssignedTagQuery.MaxTerms) return;
            var panel = new StackPanel { Spacing = 6 };
            var rows = new StackPanel { Spacing = 6 };
            var add = Button("タグ AND 条件を追加");
            var group = new Group(panel, rows, add);
            groups.Add(group);
            panel.Children.Add(Text("OR グループ"));
            panel.Children.Add(rows); panel.Children.Add(add);
            groupsPanel.Children.Add(panel);
            add.Click += (_, _) => AddTerm(group, null);
            if (initial is { Count: > 0 })
                foreach (var term in initial) AddTerm(group, term);
            else AddTerm(group, null);
            Changed();
        }

        if (applied is not null)
            foreach (var group in applied.Alternatives) AddGroup(group);
        else AddGroup(null);
        addGroup.Click += (_, _) => AddGroup(null);
        root.Children.Add(new ScrollViewer { Content = body,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        var footer = new StackPanel { Spacing = 4 };
        footer.Children.Add(error);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        var clear = Button("タグ複合条件を解除");
        var cancel = Button("キャンセル");
        var apply = Button("タグ検索を適用", true);
        cancel.IsCancel = true;
        clear.Click += (_, _) => dialog.Close(new AssignedTagSelection(null));
        cancel.Click += (_, _) => dialog.Close();
        apply.Click += (_, _) =>
        {
            var next = new AssignedTagQuery(groups.Select(g =>
                (IReadOnlyList<AssignedTagTerm>)g.Terms.Select(r => r.Read()).ToList().AsReadOnly())
                .ToList().AsReadOnly());
            try { LibraryRepository.ValidateSavedSearchQuery(new AssetQuery { AssignedTags = next }); }
            catch (ArgumentException)
            {
                error.Text = "タグ検索条件が無効です。空欄、文字数、条件数を確認してください。解除する場合は解除ボタンを使用します。";
                error.IsVisible = true;
                return;
            }
            dialog.Close(new AssignedTagSelection(next));
        };
        buttons.Children.Add(clear); buttons.Children.Add(cancel); buttons.Children.Add(apply);
        footer.Children.Add(buttons); Grid.SetRow(footer, 1); root.Children.Add(footer);
        dialog.Content = root;
        dialog.Opened += (_, _) => { if (groups.Count > 0) groups[0].Terms[0].Value.Focus(); else addGroup.Focus(); };
        return dialog;
    }
}
