using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Library;

internal static class SimilarityGeometryPreferenceUiSmoke
{
    private static void Require(bool ok,string why)
    {if(!ok)throw new InvalidOperationException("Mounted geometry preference UI: "+why);}
    private static async Task Until(Func<bool> condition,string why)
    {
        var sw=System.Diagnostics.Stopwatch.StartNew();
        while(!condition())
        {
            Require(sw.Elapsed<TimeSpan.FromSeconds(12),why);
            await Task.Delay(15);
        }
    }
    internal static async Task RunAsync(string tempRoot,Action<Window,string> capture)
    {
        if(!OperatingSystem.IsWindows())return;
        var root=Path.Combine(tempRoot,"geometry-preference-ui-mounted");var images=Path.Combine(root,"images");Directory.CreateDirectory(images);
        var first=Path.Combine(images,"source.bmp");var copy=Path.Combine(images,"copy.bmp");var mirrored=Path.Combine(images,"mirror.bmp");
        byte[] sourceBytes=SimilarityRuntimeSmoke.RegistrationFixture();
        await File.WriteAllBytesAsync(first,sourceBytes);await File.WriteAllBytesAsync(copy,sourceBytes);
        await File.WriteAllBytesAsync(mirrored,SimilarityRuntimeSmoke.RegistrationFixture(mirror:true));
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));await db.InitializeAsync();var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Geometry preference UI",images);
        await using var sync=await new WindowsLibrarySyncService(db).StartAsync(library.Id);
        var source=await repo.GetAssetAsync(library.Id,"source.bmp")??throw new InvalidOperationException("source not indexed");
        var initial=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(initial.TotalAssets==3&&initial.Ready==0,"initial source");
        var owner=new Window {Width=1000,Height=850,Content=new TextBlock{Text="geometry preference UI smoke"}};
        owner.Show();
        var review=new SimilaritySearchDialog(owner,repo,new(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision),
            source.RelativePath,sync,sync.CatalogChangeVersion);
        var window=review.WindowForSmoke;Task shown=review.ShowAsync(owner);
        try
        {
            await Until(()=>window.IsVisible&&window.GetVisualDescendants().OfType<Button>().Any(),"dialog not mounted");
            Button ButtonFor(string text)=>window.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string==text);
            var analyze=ButtonFor("未解析画像を解析（最大16件）");var normal=ButtonFor("派生画像を検索");
            var preferred=ButtonFor("変形仮説を優先して検索");var verify=ButtonFor("実バイト照合");
            var list=window.GetVisualDescendants().OfType<ListBox>().Single(c=>AutomationProperties.GetName(c)=="画像候補");
            bool HasText(string text)=>window.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains(text,StringComparison.Ordinal)==true);
            bool At(int idx,string name,string hypothesis)=>list.Items.Count==2&&list.Items[idx]?.ToString()?.Contains(name,StringComparison.Ordinal)==true&&list.Items[idx]?.ToString()?.Contains(hypothesis,StringComparison.Ordinal)==true;
            Require(preferred.IsEnabled&&AutomationProperties.GetName(preferred)=="変形仮説を優先して検索"&&!verify.IsEnabled&&list.Items.Count==0,"explicit available, no target or automatic results");
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).Ready==0,"dialog open never analyzes");
            analyze.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));await Until(()=>analyze.IsEnabled,"analysis not completed");
            var ready=await repo.LoadSimilaritySnapshotAsync(library.Id);Require(ready.Ready==3,"all fixture images analyzed");
            foreach(var name in new[]{"pHash63距離上限","pHash255距離上限"})
                window.GetVisualDescendants().OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==name).Text="0";
            normal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>normal.IsEnabled&&list.Items.Count==2,"default search not completed");
            Require(At(0,"copy.bmp","仮説 0（変形なし）")&&At(1,"mirror.bmp","仮説 1（左右反転）")&&HasText("距離順（通常の派生候補）"),"default distance order");
            list.SelectedIndex=0;await Until(()=>verify.IsEnabled,"normal selection available");
            Require(preferred.Focus(NavigationMethod.Tab,KeyModifiers.None),"preferred keyboard focus");
            preferred.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Enter});
            preferred.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyUpEvent,Key=Key.Enter});
            await Until(()=>preferred.IsEnabled&&At(0,"mirror.bmp","仮説 1（左右反転）"),"explicit preferred keyboard search");
            Require(At(1,"copy.bmp","仮説 0（変形なし）")&&list.SelectedIndex==-1&&!verify.IsEnabled&&HasText("候補 2件 / 表示 2件")&&HasText("変形仮説を優先（同じ条件と画像状態なら候補総数は同じ"),"same roster/count with selection cleared and order explanation");
            list.BringIntoView();await Task.Delay(40);capture(window,"similarity-geometry-preference-review");
            list.SelectedIndex=0;await Until(()=>verify.IsEnabled,"mirror candidate available");
            verify.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>verify.IsEnabled&&HasText("ファイルのバイト列は異なります"),"mirrored evidence still different");
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(default)==ready.GetEvidence(default),"preference not persisted or changes data");
            normal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>normal.IsEnabled&&At(0,"copy.bmp","仮説 0（変形なし）"),"explicit normal search restored");
            Require(At(1,"mirror.bmp","仮説 1（左右反転）")&&HasText("距離順（通常の派生候補）")&&!verify.IsEnabled,"normal remains unchanged");
            preferred.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>preferred.IsEnabled&&At(0,"mirror.bmp","仮説 1（左右反転）"),"second preferred search");
            list.SelectedIndex=0;await Until(()=>verify.IsEnabled,"selected mirror");
            long before=sync.CatalogChangeVersion;File.Delete(mirrored);
            await Until(()=>sync.CatalogChangeVersion!=before&&list.Items.Count==0&&!verify.IsEnabled,"watcher did not invalidate preferred results");
            Require(await repo.GetAssetAsync(library.Id,"mirror.bmp") is null,"mirror deletion applied");
            Console.WriteLine("[similarity-843-geometry-preference-mounted] PASS explicit keyboard order, same count, exact distinction, restore default and watcher invalidate");
        }
        finally
        {
            review.RequestClose();await shown;await review.CloseAndDrainAsync();owner.Close();
        }
    }
}
