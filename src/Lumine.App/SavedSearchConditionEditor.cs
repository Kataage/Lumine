using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Lumine.Library;

namespace Lumine.App;

// An independent draft initialized from the saved definition, not the live
// Browse filters. No write until explicit validated Save and revision CAS.
internal static class SavedSearchConditionEditor
{
    private sealed record Choice<T>(T Value,string Label)
    {
        public override string ToString()=>Label;
    }

    internal static Window Create(Window owner,SavedSearchDefinition definition,TagDictionaryStore? dictionary=null)
    {
        var original=definition.Query;
        var dialog=CreativeArchiveDialogs.CreateDialog(owner,"保存条件を編集",620,720);
        var root=new Grid { RowDefinitions=new RowDefinitions("*,Auto"),Margin=new Thickness(12) };
        var body=new StackPanel { Spacing=8 };
        TextBlock Text(string text)=>new() {Text=text,TextWrapping=TextWrapping.Wrap,Foreground=LumineDesign.Foreground};
        TextBox Literal(string label,string? initial,int limit)
        {
            var box=LumineDesign.ConfigureTextBox(new TextBox {Text=initial??"",MaxLength=limit,
                AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MaxHeight=100});
            AutomationProperties.SetName(box,label);
            body.Children.Add(Text(label));body.Children.Add(box);return box;
        }
        ComboBox Pick<T>(string label,IReadOnlyList<Choice<T>> choices,T current)
        {
            var box=LumineDesign.ConfigureComboBox(new ComboBox {ItemsSource=choices,
                SelectedItem=choices.First(x=>EqualityComparer<T>.Default.Equals(x.Value,current)),
                HorizontalAlignment=HorizontalAlignment.Stretch});
            AutomationProperties.SetName(box,label);body.Children.Add(Text(label));body.Children.Add(box);return box;
        }
        static T Selected<T>(ComboBox box)=>((Choice<T>)box.SelectedItem!).Value;
        // An untouched field keeps its original null/empty/literal value.
        static string? Read(TextBox box,string? initial)=>
            string.Equals(box.Text??"",initial??"",StringComparison.Ordinal) ? initial :
                string.IsNullOrEmpty(box.Text)?null:box.Text;
        body.Children.Add(Text(definition.Summary.Name+" の保存条件を編集します。現在の一時絞り込みや手動例外は変更されません。"));
        var search=Literal("検索語",original.SearchText,256);
        var folder=Literal("相対フォルダーパス（空欄で指定なし）",original.FolderPathPrefix,4096);
        var status=Literal("状態ラベル",original.StatusLabel,64);
        var color=Literal("色ラベル",original.ColorLabel,64);
        Choice<int?>[] ratings=[new(null,"指定なし"),..Enumerable.Range(0,6).Select(i=>new Choice<int?>(i,i.ToString(System.Globalization.CultureInfo.InvariantCulture)))];
        var min=Pick("最低評価",ratings,original.MinRating);
        var max=Pick("最高評価",ratings,original.MaxRating);
        var favorite=Pick("お気に入り",new Choice<bool?>[]{new(null,"指定なし"),new(true,"お気に入りのみ"),new(false,"お気に入り以外")},original.Favorite);
        Choice<AssetSortOrder>[] sorts=[
            new(AssetSortOrder.ModifiedNewest,"更新日 新しい順"),new(AssetSortOrder.ModifiedOldest,"更新日 古い順"),
            new(AssetSortOrder.CreatedNewest,"作成日 新しい順"),new(AssetSortOrder.CreatedOldest,"作成日 古い順"),
            new(AssetSortOrder.FileNameAscending,"ファイル名 A→Z"),new(AssetSortOrder.FileNameDescending,"ファイル名 Z→A"),
            new(AssetSortOrder.FileSizeLargest,"サイズ 大きい順"),new(AssetSortOrder.FileSizeSmallest,"サイズ 小さい順"),
            new(AssetSortOrder.RatingHighest,"評価 高い順"),new(AssetSortOrder.RatingLowest,"評価 低い順"),
            new(AssetSortOrder.StatusAscending,"状態 A→Z"),new(AssetSortOrder.StatusDescending,"状態 Z→A")];
        var sort=Pick("保存時の並び順",sorts,original.SortOrder);
        body.Children.Add(Text("必須タグ（すべて一致）"));
        var tagPanel=new StackPanel {Spacing=4};
        var tags=new List<TextBox>();
        var add=LumineDesign.ConfigureSecondaryButton(new Button {Content="タグ条件を追加"});
        void AddTag(string value)
        {
            if(tags.Count>=128)return;
            var row=new StackPanel {Spacing=4};
            var input=LumineDesign.ConfigureTextBox(new TextBox {Text=value,MaxLength=128,
                AcceptsReturn=true,TextWrapping=TextWrapping.Wrap});
            AutomationProperties.SetName(input,"必須タグ");
            var remove=LumineDesign.ConfigureSecondaryButton(new Button {Content="タグ条件を削除"});
            tags.Add(input);row.Children.Add(input);row.Children.Add(remove);tagPanel.Children.Add(row);
            add.IsEnabled=tags.Count<128;
            remove.Click+=(_,_)=>{tags.Remove(input);tagPanel.Children.Remove(row);add.IsEnabled=true;add.Focus();};
        }
        foreach(var tag in original.RequiredTags??Array.Empty<string>())AddTag(tag);
        add.Click+=(_,_)=>AddTag("");
        body.Children.Add(tagPanel);body.Children.Add(add);
        var generation=new GenerationSearchSelection(original.Generation,original.GenerationCoverage);
        var generationSummary=Text(generation.IsActive?GenerationSearchEditor.Summary(generation):"指定なし");
        body.Children.Add(Text("生成メタデータ検索条件"));
        body.Children.Add(generationSummary);
        var editGeneration=LumineDesign.ConfigureSecondaryButton(new Button {Content="生成条件を編集…"});
        Window? child=null;
        bool closing=false;
        dialog.Closing+=(_,_)=>{closing=true;child?.Close();};
        editGeneration.Click+=async(_,_)=>{
            if(closing||child is not null)return;
            var nested=GenerationSearchEditor.Create(dialog,generation);
            child=nested;
            try
            {
                var selected=await ProductDialogs.ShowWithFocusReturnAsync<GenerationSearchSelection?>(dialog,nested);
                if(!closing&&selected is not null)
                {
                    generation=selected;
                    generationSummary.Text=generation.IsActive?GenerationSearchEditor.Summary(generation):"指定なし";
                }
            }
            finally {child=null;}
        };
        body.Children.Add(editGeneration);
        var assigned=original.AssignedTags;
        var assignedSummary=Text(AssignedTagEditor.Summary(assigned));
        body.Children.Add(Text("タグ複合検索条件"));
        body.Children.Add(assignedSummary);
        var editAssigned=LumineDesign.ConfigureSecondaryButton(new Button {Content="タグ複合条件を編集…"});
        editAssigned.Click+=async(_,_)=>{
            if(closing||child is not null)return;
            var nested=AssignedTagEditor.Create(dialog,assigned,dictionary);
            child=nested;
            try
            {
                var selected=await ProductDialogs.ShowWithFocusReturnAsync<AssignedTagSelection?>(dialog,nested);
                if(!closing&&selected is not null)
                {
                    assigned=selected.Query;
                    assignedSummary.Text=AssignedTagEditor.Summary(assigned);
                }
            }
            finally {child=null;}
        };
        body.Children.Add(editAssigned);
        var confirm=LumineDesign.ConfigureCheckBox(new CheckBox {Content="保存条件を変更する（手動例外は維持）"});
        body.Children.Add(confirm);
        body.Children.Add(Text("条件をすべて外すとライブラリ全体が対象になります（手動除外を除く）。"));
        root.Children.Add(new ScrollViewer {Content=body,
            VerticalScrollBarVisibility=Avalonia.Controls.Primitives.ScrollBarVisibility.Auto});
        var footer=new StackPanel {Spacing=4};
        var error=Text("");error.Foreground=LumineDesign.Warning;error.IsVisible=false;
        AutomationProperties.SetName(error,"保存条件の入力エラー");
        footer.Children.Add(error);
        var buttons=new WrapPanel {HorizontalAlignment=HorizontalAlignment.Right};
        var cancel=LumineDesign.ConfigureSecondaryButton(new Button {Content="キャンセル",IsCancel=true});
        var save=LumineDesign.ConfigurePrimaryButton(new Button {Content="保存条件を更新",IsEnabled=false});
        confirm.PropertyChanged+=(_,_)=>save.IsEnabled=confirm.IsChecked==true;
        cancel.Click+=(_,_)=>dialog.Close();
        save.Click+=(_,_)=>{
            if(confirm.IsChecked!=true)return;
            var values=tags.Select(x=>x.Text??"").ToArray();
            IReadOnlyList<string>? required=values.Length==0&&original.RequiredTags is null?null:values;
            var next=generation.ApplyTo(original with {
                SearchText=Read(search,original.SearchText),FolderPathPrefix=Read(folder,original.FolderPathPrefix),
                StatusLabel=Read(status,original.StatusLabel),ColorLabel=Read(color,original.ColorLabel),
                MinRating=Selected<int?>(min),MaxRating=Selected<int?>(max),Favorite=Selected<bool?>(favorite),
                RequiredTags=required,AssignedTags=assigned,SortOrder=Selected<AssetSortOrder>(sort)});
            try {LibraryRepository.ValidateSavedSearchQuery(next);}
            catch(ArgumentException)
            {
                error.Text="保存条件が無効です。評価範囲、相対パス、タグの空欄、文字数などを確認してください。";
                error.IsVisible=true;return;
            }
            dialog.Close(next);
        };
        buttons.Children.Add(cancel);buttons.Children.Add(save);footer.Children.Add(buttons);
        Grid.SetRow(footer,1);root.Children.Add(footer);dialog.Content=root;return dialog;
    }
}
