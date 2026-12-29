using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Library;

internal static class SimilarityBackgroundUiSmoke
{
    private static void Require(bool ok,string why)
    {if(!ok)throw new InvalidOperationException("Mounted background UI: "+why);}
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
        var root=Path.Combine(tempRoot,"background-ui-mounted");var images=Path.Combine(root,"images");Directory.CreateDirectory(images);
        var alpha=Path.Combine(images,"alpha.png");var black=Path.Combine(images,"black.png");
        await File.WriteAllBytesAsync(alpha,AlphaFixture());
        await File.WriteAllBytesAsync(black,OpaqueFixture());
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));await db.InitializeAsync();var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Background UI",images);
        await using var sync=await new WindowsLibrarySyncService(db).StartAsync(library.Id);
        var source=await repo.GetAssetAsync(library.Id,"alpha.png")??throw new InvalidOperationException("alpha not indexed");
        var initial=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(initial.TotalAssets==2&&initial.Ready==0,"initial source fixture");
        var owner=new Window {Width=1000,Height=850,Content=new TextBlock{Text="background UI smoke"}};
        owner.Show();
        var review=new SimilaritySearchDialog(owner,repo,new(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision),
            source.RelativePath,sync,sync.CatalogChangeVersion);
        var window=review.WindowForSmoke;
        Task shown=review.ShowAsync(owner);
        try
        {
            await Until(()=>window.IsVisible&&window.GetVisualDescendants().OfType<Button>().Any(),"dialog not mounted");
            Button ButtonFor(string text)=>window.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string==text);
            var mode=window.GetVisualDescendants().OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="特徴量の解析範囲");
            var sourceButton=ButtonFor("検索元の特徴量を取得");var batch=ButtonFor("未解析画像を解析（最大16件）");
            var search=ButtonFor("背景違い候補を検索");
            var exact=ButtonFor("実バイト照合");
            var list=window.GetVisualDescendants().OfType<ListBox>().Single(c=>AutomationProperties.GetName(c)=="画像候補");
            Require(mode.SelectedIndex==0&&mode.IsEnabled&&sourceButton.IsEnabled,"normal default");
            Require((await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id)).Analyzed==0&&
                (await repo.LoadSimilaritySnapshotAsync(library.Id)).Ready==0,"dialog open must not analyze");
            sourceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>sourceButton.IsEnabled,"legacy source action did not complete");
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).Ready==1&&
                (await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id)).Analyzed==0,"legacy source action not opt-in");
            mode.SelectedIndex=1;
            Require((await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id)).Analyzed==0,"mode selection must not analyze");
            batch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>batch.IsEnabled,"background batch did not complete");
            var bg=await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id);
            Require(bg.Analyzed==2&&bg.Transparent==1&&bg.Opaque==1,"background vector coverage");
            foreach(var name in new[]{"dHash64距離上限","pHash63距離上限","pHash255距離上限"})
                window.GetVisualDescendants().OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==name).Text="0";
            search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>search.IsEnabled,"background search did not complete");
            Require(list.Items.Count==1&&list.Items[0]?.ToString()?.Contains("black.png",StringComparison.Ordinal)==true&&
                list.Items[0]?.ToString()?.Contains("背景違い仮説",StringComparison.Ordinal)==true,"separate labeled candidate");
            list.SelectedIndex=0;
            await Until(()=>exact.IsEnabled,"candidate not selectable");
            exact.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>exact.IsEnabled,"exact comparison did not complete");
            Require(window.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text=="ファイルのバイト列は異なります。"),
                "background candidate must not be declared exact");
            capture(window,"similarity-background-review");
            long before=sync.CatalogChangeVersion;File.Delete(black);
            await Until(()=>sync.CatalogChangeVersion!=before&&list.Items.Count==0&&!exact.IsEnabled,"watcher did not invalidate background results");
            Require(await repo.GetAssetAsync(library.Id,"black.png") is null,"source deletion not applied");
            Console.WriteLine("[similarity-843-background-mounted] PASS normal default, explicit opt-in, actual search, exact separation, watcher invalidate");
        }
        finally
        {
            review.RequestClose();await shown;await review.DisposeAsync();owner.Close();
        }
    }
    internal static byte[] AlphaFixture()=>Convert.FromBase64String(Alpha);
    internal static byte[] OpaqueFixture()=>Convert.FromBase64String(Black);
    private const string Alpha="iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAABhklEQVR42u2bTXLDIAxGnU52rHyIrDgCJ+gtzMngps6mnUkolgDhTGf8WPrnM36x+CTZuS3KeHyvu7K/3BSL/dmoHyub08v+W6f+m97XcvEBAAAAAACXHveGY2JpPcooj8vGOSZhTma9e3B+ly7wcKucJzjFh926H0w4TdLfpB8oKPqsAQAAAACwQYP1jFqjVa92zpAeT0Bw3uLD+cfnpfM1/SwlTZp+MOYRLIIAAAA2aB3RaI150r0MVY2EAHmA8y31/OHjb63nw7t+HMgjWvsF1VAhBACADX7eej5cNSZJjxAAAHmA36S4meDzmxSzle8LpH7Bn76BtR9BCGCD5zYsf8+bqXc016EGLSEAAACQByyKj+fSezv6BRPq+XO/X+AJaLCKPOE6/7ZqZBEEAAAAcPk8oPW9QHWV1X3Y9/TtU28eEYzfL/Q0Rc+qGtNJVeiRJtUgAAAAAAAA4CUP2CTrUXw4VertXPH51NgvSJ0+r/cjlP81EgIAAAAAAHBpG1wu/m7wCQ6MWXeoQtZKAAAAAElFTkSuQmCC";
    private const string Black="iVBORw0KGgoAAAANSUhEUgAAAEAAAABACAYAAACqaXHeAAADoElEQVR42mNkYGD4z4AHqHoKMpAif2npaxT+k5Of8eqfouKCV34T6x0MsWIXUzjbffJqvPqZ/5ej8P8lbkPhMzGMcDAaAKMBMBoAowEwogELIQUvL31lYGBgYBDX4ybKQL1oUZKqQUIAucqDgd49p8mP8fleqAFgza2Noej2z6dwNh8rOwMDAwODNbcqVgMX5B3Ba+GqZ3EM0wqPYohn9VsT1c4wnDwRrzynpzkDAwMDg0BFFPZ2CrfgaBYYDYDRABgNgNEAIKkaVGWXRrBNIKXokTO3MdTZmKgSZQmsxEcGsJqB7zE7XKxR1pVkD8BK/w8dy3DKjaYAfCkAWzsAGXStWYVT7s6DlwwHVlTgHy/AUQ+vYbkGaSe8O4Po+7+7hqFOv3k1UeafYRHAkDPh1mZY881lNAWMBsBoAIwGAPm9QUKgY/pWFH5FpjdR+vqnhUIKwaVnqOIRk/pSDLEzjd2jKWA0AAhlga5Xq/AquJY1Cadc9b6lDLwsbChi6O0KVv5YvOa7uiLGCq5ebcWQJ9ROmWaihVfehQfV/gKR2aMpYDQARgOAStVgq1M0xphe8oRZZJunrV2NIbZvOaaYU2Qr0Wai5/kJb1JHU8BoAIwGAAIwRgo6YqwPmCydjehvExi3f9/tjFdeiTmEwZIFd5OUkPkNGwTwyp96JIR/vADN/Oynr0ZTwGgAIFeDyMkdBnKfToWzv26HNHW5PcvIssCSpZvh+J9SrOLUAE3FkLnLul7i5i6nSouNpoDRABgNgNEAQBSC2PrbL5DG2H9dWQ+ld2I1oPDkT4L18N2vv7D08yHr9bI2fMOr/8ESHQyxklmI9QvroOMRO7nVsOr/ffXwaAoguTcoodQGZ398vZ5iS+K42TDEFmFJFcSCnjTE3OVGaEvvb84tDHXMU9RGy4DRABgNgNEAGA0AvOMBDAT2C7R3CzMwMDAwrFn5BUMuJJyHYH8+ROcOXvlYNSk4e6aDDsnjBU8DV+KVT3WsJL0axOqRcB4MsTUrvzDwHf2NOuDQIkZSDCB7Ov3AFUwFnrYUxfDB66hzl/aa3qNZYDQARgNgNABGA2A0AGDtAGtZQYx2QJKBDNH1sF3WIbzyrPwqDOySNnjHC/CB8/39eOWrmScTHI9ABnMuzhpNAaMBMBoAowEwGgCjAQDrDSJXeTAw78ITOJvvNWQ6uTJOnSwL2CVtGH4+P4JVnBpg878lDAwMDAy+TDFEqU/RT0PhAwBQwNPwcPJa9QAAAABJRU5ErkJggg==";
}
