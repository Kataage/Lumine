using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Library;

namespace Lumine.App;

internal sealed record SavedSearchSelectedAsset(long Id, long SourceRevision, string Name);
internal sealed record SavedSearchOverrideChoice(SavedSearchSummary Target, SavedSearchDisposition Disposition);

// Modal owns a bounded immutable selection and explicit intent, not the
// repository or a live grid selection. No write on selection change.
internal static class SavedSearchOverrideDialog
{
    private sealed record Item(SavedSearchSummary Summary)
    {
        public override string ToString() => Summary.Name;
    }

    private static TextBlock Text(string text) => new()
    {
        Text = text, TextWrapping = TextWrapping.Wrap, Foreground = LumineDesign.Foreground
    };

    internal static Window Create(Window owner, IReadOnlyList<SavedSearchSummary> folders,
        IReadOnlyList<SavedSearchSelectedAsset> selection, long? activeId)
    {
        var dialog = CreativeArchiveDialogs.CreateDialog(owner, "スマートフォルダーの手動指定", 560, 560);
        var root = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12) };
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(Text($"選択画像：{selection.Count:N0}件"));
        foreach (var asset in selection.Take(5))
            body.Children.Add(Text(asset.Name));
        if (selection.Count > 5)
            body.Children.Add(Text($"ほか{selection.Count-5:N0}件"));
        body.Children.Add(Text("対象のスマートフォルダー"));
        var items = folders.Select(x=>new Item(x)).ToArray();
        var list = new ListBox
        {
            ItemsSource = items, MaxHeight = 160, MinHeight = 64,
            SelectedItem = items.FirstOrDefault(x=>x.Summary.Id==activeId),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetName(list,"手動指定の対象スマートフォルダー");
        body.Children.Add(list);
        body.Children.Add(Text("元画像、タグ、評価、保存検索条件は変更されません。選択した画像の所属だけを指定します。"));
        var include = LumineDesign.ConfigureSecondaryButton(new Button { Content = "手動追加（条件に一致しなくても含める）" });
        var exclude = LumineDesign.ConfigureSecondaryButton(new Button { Content = "手動除外（条件に一致しても除外する）" });
        var automatic = LumineDesign.ConfigureSecondaryButton(new Button { Content = "自動分類に戻す（手動指定を解除）" });
        void Choose(SavedSearchDisposition disposition)
        {
            if (list.SelectedItem is Item item)
                dialog.Close(new SavedSearchOverrideChoice(item.Summary, disposition));
        }
        include.Click += (_,_) => Choose(SavedSearchDisposition.Include);
        exclude.Click += (_,_) => Choose(SavedSearchDisposition.Exclude);
        automatic.Click += (_,_) => Choose(SavedSearchDisposition.Automatic);
        void Validate()
        {
            include.IsEnabled = exclude.IsEnabled = automatic.IsEnabled = list.SelectedItem is Item;
        }
        list.SelectionChanged += (_,_) => Validate();
        Validate();
        body.Children.Add(include);
        body.Children.Add(exclude);
        body.Children.Add(automatic);
        body.Children.Add(Text("最後の手動指定はスマートフォルダー管理画面から取り消せます。変更済みの画像やフォルダーには適用できません。"));
        root.Children.Add(new ScrollViewer { Content = body,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto });
        var cancel = LumineDesign.ConfigureSecondaryButton(new Button { Content = "キャンセル", IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right });
        cancel.Click += (_,_) => dialog.Close();
        Grid.SetRow(cancel,1);
        root.Children.Add(cancel);
        dialog.Content = root;
        return dialog;
    }
}
