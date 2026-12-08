using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Library;

namespace Lumine.App;

// Read-only presentation and explicit choice. Repository operations occur
// after this modal closes, owned by MainWindow, never in selection events.
internal sealed record SavedSearchManagerChoice(long? OpenId = null, string? CreateName = null);

internal static class SavedSearchManagerDialog
{
    private sealed record Item(SavedSearchSummary Summary)
    {
        public override string ToString() => Summary.Name;
    }

    private static TextBlock Text(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.Foreground
    };

    internal static Window Create(Window owner, IReadOnlyList<SavedSearchSummary> items, BrowseFilterState state)
    {
        var dialog = CreativeArchiveDialogs.CreateDialog(owner, "スマートフォルダー", 580, 560);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Text("保存した検索条件で画像を自動分類します。元画像・タグは変更されません。"));
        if (state.SavedSearch is { } active)
            body.Children.Add(Text("表示中：" + active.Summary.Name + "。開き直すと一時絞り込みは解除されます。"));
        var rows = items.Select(item => new Item(item)).ToArray();
        var list = new ListBox
        {
            ItemsSource = rows, MaxHeight = 240, MinHeight = 72,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = rows.FirstOrDefault(row => row.Summary.Id == state.SavedSearch?.Summary.Id)
        };
        AutomationProperties.SetName(list, "保存済みスマートフォルダー");
        body.Children.Add(Text("保存済み"));
        body.Children.Add(list);
        if (items.Count == 0) body.Children.Add(Text("保存済みのスマートフォルダーはありません。"));

        var open = LumineDesign.ConfigurePrimaryButton(new Button
        { Content = "選択したフォルダーを開く", IsEnabled = list.SelectedItem is Item });
        list.SelectionChanged += (_, _) => open.IsEnabled = list.SelectedItem is Item;
        open.Click += (_, _) =>
        {
            if (list.SelectedItem is Item item)
                dialog.Close(new SavedSearchManagerChoice(OpenId: item.Summary.Id));
        };
        body.Children.Add(open);
        if (state.SavedSearch is null)
        {
            body.Children.Add(Text("現在適用されている検索条件を保存"));
            var name = LumineDesign.ConfigureTextBox(new TextBox
            { PlaceholderText = "フォルダー名", MaxLength = 128 });
            AutomationProperties.SetName(name, "スマートフォルダー名");
            body.Children.Add(name);
            var all = LumineDesign.ConfigureCheckBox(new CheckBox
            {
                Content = "ライブラリ全体を対象にする", IsVisible = !state.HasFilters
            });
            if (!state.HasFilters) body.Children.Add(all);
            var save = LumineDesign.ConfigureSecondaryButton(new Button
            { Content = "保存して開く", IsEnabled = false });
            void Validate() => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text)
                && (state.HasFilters || all.IsChecked == true);
            name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Validate(); };
            all.PropertyChanged += (_, _) => Validate();
            save.Click += (_, _) =>
            {
                if (save.IsEnabled && name.Text is { } value)
                    dialog.Close(new SavedSearchManagerChoice(CreateName: value));
            };
            body.Children.Add(save);
        }
        else
            body.Children.Add(Text("別の条件を保存するには、表示中のスマートフォルダーを閉じてから検索してください。"));

        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto };
        root.Children.Add(scroll);
        var close = LumineDesign.ConfigureSecondaryButton(new Button { Content = "閉じる", IsCancel = true });
        close.Click += (_, _) => dialog.Close();
        var footer = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0,8,0,0) };
        footer.Children.Add(close);
        Grid.SetRow(footer, 1);
        root.Children.Add(footer);
        dialog.Content = root;
        return dialog;
    }
}
