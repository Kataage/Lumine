using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Library;

namespace Lumine.App;

internal enum SavedSearchManagerAction { Open, Create, Rename, ReplaceConditions, Delete, Restore, UndoOverride, EditConditions, UndoDefinition }
internal sealed record SavedSearchManagerChoice(SavedSearchManagerAction Action,
    SavedSearchSummary? Target = null, string? Name = null);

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

    internal static Window Create(Window owner, IReadOnlyList<SavedSearchSummary> items, BrowseFilterState state,
        AssetQuery applied, SavedSearchSummary? deleted, string? overrideUndoName = null,
        string? definitionUndoName = null)
    {
        var dialog = CreativeArchiveDialogs.CreateDialog(owner, "スマートフォルダー", 580, 700);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Text("保存した検索条件で画像を自動分類します。元画像・タグは変更されません。"));
        if (state.SavedSearch is { } active)
            body.Children.Add(Text("表示中：" + active.Summary.Name + "。開き直すと一時絞り込みは解除されます。"));
        var rows = items.Select(item => new Item(item)).ToArray();
        var list = new ListBox
        {
            ItemsSource = rows, MaxHeight = 180, MinHeight = 72,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            SelectedItem = rows.FirstOrDefault(row => row.Summary.Id == state.SavedSearch?.Summary.Id)
        };
        AutomationProperties.SetName(list, "保存済みスマートフォルダー");
        body.Children.Add(Text("保存済み"));
        body.Children.Add(list);
        if (items.Count == 0) body.Children.Add(Text("保存済みのスマートフォルダーはありません。"));

        bool canSave = state.SavedSearch is null && applied.SavedSearch is null;
        bool unrestricted = string.IsNullOrWhiteSpace(applied.SearchText) &&
            (applied.RequiredTags?.Count ?? 0) == 0 && applied.MinRating is null &&
            applied.MaxRating is null && applied.Favorite is null &&
            string.IsNullOrWhiteSpace(applied.StatusLabel) && string.IsNullOrWhiteSpace(applied.ColorLabel) &&
            string.IsNullOrWhiteSpace(applied.FolderPathPrefix) && applied.Generation is null &&
            applied.GenerationCoverage is null && applied.AssignedTags is null;

        var open = LumineDesign.ConfigurePrimaryButton(new Button { Content = "選択したフォルダーを開く" });
        var renameName = LumineDesign.ConfigureTextBox(new TextBox { PlaceholderText = "変更後の名前", MaxLength = 128 });
        AutomationProperties.SetName(renameName, "変更後のスマートフォルダー名");
        var rename = LumineDesign.ConfigureSecondaryButton(new Button { Content = "名前を変更" });
        var edit = LumineDesign.ConfigureSecondaryButton(new Button { Content = "保存条件を編集…" });
        var replaceConfirm = LumineDesign.ConfigureCheckBox(new CheckBox
        {
            Content = unrestricted
                ? "保存条件をライブラリ全体に置き換える（手動例外は維持）"
                : "現在適用済みの検索条件で置き換える（手動例外は維持）",
            IsVisible = canSave
        });
        var replace = LumineDesign.ConfigureSecondaryButton(new Button
        { Content = "保存条件を置き換えて開く", IsVisible = canSave });
        var deleteConfirm = LumineDesign.ConfigureCheckBox(new CheckBox
        {
            Content = "選択したフォルダーを削除する（元画像は残る）"
        });
        var delete = LumineDesign.ConfigureDangerButton(new Button { Content = "フォルダーを削除" });

        Item? Selected() => list.SelectedItem as Item;
        void Validate()
        {
            bool selected = Selected() is not null;
            open.IsEnabled = selected;
            edit.IsEnabled = selected;
            renameName.IsEnabled = selected;
            rename.IsEnabled = selected && !string.IsNullOrWhiteSpace(renameName.Text);
            replaceConfirm.IsEnabled = selected && canSave;
            replace.IsEnabled = selected && canSave && replaceConfirm.IsChecked == true;
            deleteConfirm.IsEnabled = selected;
            delete.IsEnabled = selected && deleteConfirm.IsChecked == true;
        }
        void ResetSelection()
        {
            renameName.Text = Selected()?.Summary.Name ?? string.Empty;
            replaceConfirm.IsChecked = false;
            deleteConfirm.IsChecked = false;
            Validate();
        }
        void Choose(SavedSearchManagerAction action, string? name = null)
        {
            if (Selected() is Item item)
                dialog.Close(new SavedSearchManagerChoice(action, item.Summary, name));
        }
        list.SelectionChanged += (_, _) => ResetSelection();
        renameName.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) Validate(); };
        replaceConfirm.PropertyChanged += (_, _) => Validate();
        deleteConfirm.PropertyChanged += (_, _) => Validate();
        open.Click += (_, _) => Choose(SavedSearchManagerAction.Open);
        edit.Click += (_, _) => Choose(SavedSearchManagerAction.EditConditions);
        rename.Click += (_, _) => { if (rename.IsEnabled) Choose(SavedSearchManagerAction.Rename, renameName.Text); };
        replace.Click += (_, _) => { if (replace.IsEnabled) Choose(SavedSearchManagerAction.ReplaceConditions); };
        delete.Click += (_, _) => { if (delete.IsEnabled) Choose(SavedSearchManagerAction.Delete); };
        body.Children.Add(open);
        body.Children.Add(Text("選択したフォルダーの管理"));
        body.Children.Add(renameName);
        body.Children.Add(rename);
        body.Children.Add(edit);
        if (canSave)
        {
            body.Children.Add(replaceConfirm);
            body.Children.Add(replace);
        }
        body.Children.Add(deleteConfirm);
        body.Children.Add(delete);
        ResetSelection();

        if (definitionUndoName is not null)
        {
            body.Children.Add(Text("直前の名前・条件変更：" + definitionUndoName + "（ライブラリ切り替え・終了まで）"));
            var undo = LumineDesign.ConfigureSecondaryButton(new Button { Content = "名前・条件変更を取り消す" });
            undo.Click += (_, _) => dialog.Close(new SavedSearchManagerChoice(SavedSearchManagerAction.UndoDefinition));
            body.Children.Add(undo);
        }
        if (overrideUndoName is not null)
        {
            body.Children.Add(Text("直前の手動指定：" + overrideUndoName + "（ライブラリ切り替え・終了まで）"));
            var undo = LumineDesign.ConfigureSecondaryButton(new Button { Content = "手動指定を取り消す" });
            undo.Click += (_, _) => dialog.Close(new SavedSearchManagerChoice(SavedSearchManagerAction.UndoOverride));
            body.Children.Add(undo);
        }
        if (deleted is not null)
        {
            body.Children.Add(Text("直近の削除：" + deleted.Name + "（次の削除で取り消し情報は置き換わります）"));
            var restore = LumineDesign.ConfigureSecondaryButton(new Button { Content = "削除を取り消す" });
            restore.Click += (_, _) => dialog.Close(new SavedSearchManagerChoice(SavedSearchManagerAction.Restore, deleted));
            body.Children.Add(restore);
        }
        if (canSave)
        {
            body.Children.Add(Text("現在適用済みの検索条件を新規保存"));
            var name = LumineDesign.ConfigureTextBox(new TextBox { PlaceholderText = "フォルダー名", MaxLength = 128 });
            AutomationProperties.SetName(name, "スマートフォルダー名");
            body.Children.Add(name);
            var all = LumineDesign.ConfigureCheckBox(new CheckBox { Content = "ライブラリ全体を対象にする" });
            if (unrestricted) body.Children.Add(all);
            var save = LumineDesign.ConfigureSecondaryButton(new Button { Content = "保存して開く", IsEnabled = false });
            void ValidateCreate() => save.IsEnabled = !string.IsNullOrWhiteSpace(name.Text)
                && (!unrestricted || all.IsChecked == true);
            name.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) ValidateCreate(); };
            all.PropertyChanged += (_, _) => ValidateCreate();
            save.Click += (_, _) =>
            {
                if (save.IsEnabled && name.Text is { } value)
                    dialog.Close(new SavedSearchManagerChoice(SavedSearchManagerAction.Create, Name: value));
            };
            body.Children.Add(save);
        }
        else
            body.Children.Add(Text("新規保存や現在の検索条件で置き換える場合は、表示中のスマートフォルダーを閉じてください。保存条件の直接編集はここから行えます。"));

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
