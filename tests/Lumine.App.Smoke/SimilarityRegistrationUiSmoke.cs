using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Library;

internal static class SimilarityRegistrationUiSmoke
{
    private static void Require(bool ok,string why)
    {if(!ok)throw new InvalidOperationException("Mounted registration UI: "+why);}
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
        var root=Path.Combine(tempRoot,"registration-ui-mounted");var images=Path.Combine(root,"images");Directory.CreateDirectory(images);
        var first=Path.Combine(images,"first.bmp");var second=Path.Combine(images,"shifted.bmp");
        await File.WriteAllBytesAsync(first,SimilarityRuntimeSmoke.RegistrationFixture());
        await File.WriteAllBytesAsync(second,SimilarityRuntimeSmoke.RegistrationFixture(4));
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));await db.InitializeAsync();var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Registration UI",images);
        await using var sync=await new WindowsLibrarySyncService(db).StartAsync(library.Id);
        var source=await repo.GetAssetAsync(library.Id,"first.bmp")??throw new InvalidOperationException("first not indexed");
        var initial=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(initial.TotalAssets==2&&initial.Ready==0,"initial source");
        var owner=new Window {Width=1000,Height=850,Content=new TextBlock{Text="registration UI smoke"}};
        owner.Show();
        var review=new SimilaritySearchDialog(owner,repo,new(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision),
            source.RelativePath,sync,sync.CatalogChangeVersion);
        var window=review.WindowForSmoke;
        Task shown=review.ShowAsync(owner);
        try
        {
            await Until(()=>window.IsVisible&&window.GetVisualDescendants().OfType<Button>().Any(),"dialog not mounted");
            Button ButtonFor(string text)=>window.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string==text);
            var analyze=ButtonFor("未解析画像を解析（最大16件）");
            var search=ButtonFor("完全重複候補を検索");var normal=ButtonFor("画像を並べて比較");
            var registration=ButtonFor("位置ずれを補正して比較");
            var list=window.GetVisualDescendants().OfType<ListBox>().Single(c=>AutomationProperties.GetName(c)=="画像候補");
            bool HasText(string text)=>window.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains(text,StringComparison.Ordinal)==true);
            Require(!registration.IsEnabled&&AutomationProperties.GetName(registration)=="位置ずれを補正して比較","disabled until target and named");
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).Ready==0,"dialog open never analyzes");
            analyze.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>analyze.IsEnabled,"analysis did not complete");
            var ready=await repo.LoadSimilaritySnapshotAsync(library.Id);
            Require(ready.Ready==2,"actual indexed pair ready");
            search.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>search.IsEnabled,"exact-size search did not complete");
            Require(list.Items.Count==1&&list.Items[0]?.ToString()?.Contains("shifted.bmp",StringComparison.Ordinal)==true,"actual same-size candidate");
            list.SelectedIndex=0;
            await Until(()=>registration.IsEnabled,"selected candidate not enabled");
            list.BringIntoView();
            await Until(()=>list.GetVisualDescendants().OfType<ListBoxItem>().Any(item=>item.IsSelected),
                "selected candidate visual row realized before contrast measurement");
            var selectedRow=SimilarityCandidateLimitUiSmoke.SelectedRow(list);
            selectedRow.BringIntoView();
            await Until(()=>selectedRow.TranslatePoint(new Avalonia.Point(12,10),window) is { } point
                && point.Y>=0&&point.Y<window.Bounds.Height-45,
                "selected row visible for contrast/interaction witness");
            window.MouseMove(new Avalonia.Point(window.Bounds.Width-2,window.Bounds.Height-2));
            await Until(()=>SimilarityCandidateLimitUiSmoke.SelectedPresenter(list).Background is ISolidColorBrush idle
                && idle.Color==LumineDesign.InteractionSelectedColor,"selected candidate idle color");
            double selectedContrast=SimilarityCandidateLimitUiSmoke.SelectedContrast(list,LumineDesign.InteractionSelectedColor);
            Require(selectedRow.Focus(NavigationMethod.Tab,KeyModifiers.None),"selected candidate keyboard focus");
            await Until(()=>SimilarityCandidateLimitUiSmoke.SelectedPresenter(list).BorderBrush is ISolidColorBrush focus
                && focus.Color==LumineDesign.FocusColor,"selected candidate focus outline");
            var rowPoint=selectedRow.TranslatePoint(new Avalonia.Point(12,10),window)!.Value;
            window.MouseMove(rowPoint);
            await Until(()=>SimilarityCandidateLimitUiSmoke.SelectedPresenter(list).Background is ISolidColorBrush hover
                && hover.Color==LumineDesign.InteractionSelectedHoverColor,"selected candidate hover color");
            double hoverContrast=SimilarityCandidateLimitUiSmoke.SelectedContrast(list,LumineDesign.InteractionSelectedHoverColor);
            window.MouseDown(rowPoint,MouseButton.Left);
            try
            {
                await Until(()=>SimilarityCandidateLimitUiSmoke.SelectedPresenter(list).Background is ISolidColorBrush pressed
                    && pressed.Color==LumineDesign.InteractionPressedColor,"selected candidate pressed color");
                _=SimilarityCandidateLimitUiSmoke.SelectedContrast(list,LumineDesign.InteractionPressedColor);
            }
            finally{window.MouseUp(rowPoint,MouseButton.Left);}
            window.MouseMove(new Avalonia.Point(window.Bounds.Width-2,window.Bounds.Height-2));
            Require(list.SelectedIndex==0,"pointer and keyboard state retained selected candidate");
            list.IsEnabled=false;
            Require(!selectedRow.IsEffectivelyEnabled,"disabled list remains disabled");
            list.IsEnabled=true;
            Require(list.SelectedIndex==0&&selectedRow.IsEffectivelyEnabled,"re-enabled list preserves selection");
            Console.WriteLine(FormattableString.Invariant($"[similarity-selected-contrast] normal={selectedContrast:F3}:1 hover={hoverContrast:F3}:1; focus/pressed/disabled preserved"));
            Require(!HasText("位置ずれ補正："),"no implicit registered evidence");
            Require(registration.Focus(NavigationMethod.Tab,KeyModifiers.None),"keyboard focus");
            registration.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Enter});
            registration.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyUpEvent,Key=Key.Enter});
            await Until(()=>registration.IsEnabled&&HasText("位置ずれ補正："),"keyboard comparison did not complete");
            Require(HasText("X -4px / Y 0px")&&HasText("96.875%")&&HasText("→ 0.00")&&
                HasText("表示画像は補正前")&&HasText("順位・同一性・派生方向を確定するものではありません"),"display actual shift, overlap, residual and scope");
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(default)==ready.GetEvidence(default),"comparison no catalog writes");
            var details=window.GetVisualDescendants().OfType<TextBlock>().Single(t=>t.Text?.Contains("位置ずれ補正：",StringComparison.Ordinal)==true);
            var inheritedPreviewLabel=window.GetVisualDescendants().OfType<TextBlock>().Single(t=>t.Text=="検索元画像");
            Require(details.FontSize>=inheritedPreviewLabel.FontSize&&Math.Abs(details.FontSize-LumineDesign.BodyFontSize)<0.01,
                "comparison evidence must retain inherited baseline body readability");
            Console.WriteLine(FormattableString.Invariant($"[similarity-body-size] inheritedPreviewLabel={inheritedPreviewLabel.FontSize:F1}; evidenceBody={details.FontSize:F1}"));
            details.BringIntoView();
            await Until(()=>details.TranslatePoint(new Avalonia.Point(0,0),window) is { } top
                &&top.Y>=0&&top.Y+details.Bounds.Height<=window.Bounds.Height-35,
                "registration evidence visible at screenshot anchor");
            capture(window,"similarity-registration-review");
            normal.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>normal.IsEnabled&&!HasText("位置ずれ補正："),"normal comparison retained registered evidence");
            Require(HasText("局所差分"),"normal comparison still rendered");
            registration.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>registration.IsEnabled&&HasText("位置ずれ補正："),"second registered comparison did not complete");
            long before=sync.CatalogChangeVersion;File.Delete(second);
            await Until(()=>sync.CatalogChangeVersion!=before&&list.Items.Count==0&&!registration.IsEnabled&&!HasText("位置ずれ補正："),"watcher did not invalidate registered comparison");
            Require(await repo.GetAssetAsync(library.Id,"shifted.bmp") is null,"deletion applied");
            Console.WriteLine("[similarity-843-registration-mounted] PASS explicit keyboard action, real shift, normal mode, catalog unchanged, watcher invalidate");
        }
        finally
        {
            await review.DisposeAsync();await shown;await review.DisposeAsync();owner.Close();
        }
    }
}
