using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Lumine.App;
using Lumine.Core.Similarity;
using Lumine.Library;

internal static class SimilarityCandidateLimitUiSmoke
{
    private static void Require(bool ok,string why)
    {if(!ok)throw new InvalidOperationException("Mounted candidate limit UI: "+why);}

    private static async Task Until(Func<bool> condition,string why)
    {
        var sw=System.Diagnostics.Stopwatch.StartNew();
        while(!condition())
        {
            Require(sw.Elapsed<TimeSpan.FromSeconds(12),why);
            await Task.Delay(15);
        }
    }

    internal static ListBoxItem SelectedRow(ListBox list) =>
        list.GetVisualDescendants().OfType<ListBoxItem>().Single(item=>item.IsSelected);

    internal static ContentPresenter SelectedPresenter(ListBox list) =>
        SelectedRow(list).GetVisualDescendants().OfType<ContentPresenter>()
            .Single(p=>p.Name=="PART_ContentPresenter");

    internal static double SelectedContrast(ListBox list,Color expectedBackground)
    {
        var p=SelectedPresenter(list);
        Require(p.Background is ISolidColorBrush bg&&bg.Color==expectedBackground
            &&p.Foreground is ISolidColorBrush fg&&fg.Color.A==255,
            "selected candidate uses scoped product colors");
        var background=((ISolidColorBrush)p.Background!).Color;
        var foreground=((ISolidColorBrush)p.Foreground!).Color;
        static double Luminance(Color color)
        {
            static double Linear(byte value)
            {
                double v=value/255.0;
                return v<=0.04045?v/12.92:Math.Pow((v+0.055)/1.055,2.4);
            }
            return 0.2126*Linear(color.R)+0.7152*Linear(color.G)+0.0722*Linear(color.B);
        }
        double contrast=(Math.Max(Luminance(background),Luminance(foreground))+0.05)/
            (Math.Min(Luminance(background),Luminance(foreground))+0.05);
        Require(contrast>=4.5&&p.BorderThickness.Left>=1&&p.BorderBrush is ISolidColorBrush border&&border.Color.A==255,
            "selected small text contrast and non-fill selection outline");
        Require(p.FontWeight==FontWeight.SemiBold,"selected row additionally uses semibold text");
        return contrast;
    }

    // Only add valid tEXt metadata to the existing synthetic PNGs. IDAT,
    // alpha, dimensions and decoded pixels are untouched; equal payload
    // lengths deliberately preserve exact-size paging without byte equality.
    private static byte[] WithExportLabel(byte[] png,int number)
    {
        Require(png.AsSpan(png.Length-8,4).SequenceEqual("IEND"u8),"fixture IEND");
        byte[] data=Encoding.ASCII.GetBytes("Fixture\0export-"+number.ToString("D3",CultureInfo.InvariantCulture));
        using var output=new MemoryStream(png.Length+data.Length+12);
        output.Write(png.AsSpan(0,png.Length-12));
        Span<byte> word=stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word,(uint)data.Length);output.Write(word);
        ReadOnlySpan<byte> type="tEXt"u8;
        output.Write(type);output.Write(data);
        uint crc=0xffffffff;
        foreach(byte b in type)crc=Crc(crc,b);
        foreach(byte b in data)crc=Crc(crc,b);
        BinaryPrimitives.WriteUInt32BigEndian(word,~crc);output.Write(word);
        output.Write(png.AsSpan(png.Length-12));
        return output.ToArray();
    }

    private static uint Crc(uint c,byte b)
    {
        c^=b;
        for(int i=0;i<8;i++)c=(c&1)!=0?(c>>1)^0xedb88320u:c>>1;
        return c;
    }

    internal static async Task RunAsync(string tempRoot,Action<Window,string> capture)
    {
        if(!OperatingSystem.IsWindows())return;
        const int alphaCount=258,opaqueCount=66;
        const string sourceName="source.png";
        var root=Path.Combine(tempRoot,"similarity-candidate-limit-ui");
        var images=Path.Combine(root,"images");Directory.CreateDirectory(images);
        byte[] alpha=SimilarityBackgroundUiSmoke.AlphaFixture();
        byte[] opaque=SimilarityBackgroundUiSmoke.OpaqueFixture();
        var names=new List<string>{sourceName};
        await File.WriteAllBytesAsync(Path.Combine(images,sourceName),WithExportLabel(alpha,0));
        for(int i=1;i<=alphaCount;i++)
        {
            string name="alpha-"+i.ToString("D3",CultureInfo.InvariantCulture)+".png";
            names.Add(name);
            await File.WriteAllBytesAsync(Path.Combine(images,name),WithExportLabel(alpha,i));
        }
        for(int i=1;i<=opaqueCount;i++)
        {
            string name="opaque-"+i.ToString("D3",CultureInfo.InvariantCulture)+".png";
            names.Add(name);
            await File.WriteAllBytesAsync(Path.Combine(images,name),WithExportLabel(opaque,i));
        }
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Candidate limit UI",images);
        await using var sync=await new WindowsLibrarySyncService(db).StartAsync(library.Id);
        var initial=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(initial.TotalAssets==1+alphaCount+opaqueCount&&initial.Ready==0,"all real fixtures indexed, none implicitly analyzed");
        var assets=new Dictionary<long,AssetInfo>();
        var coordinator=new SimilarityAnalysisCoordinator(repo);
        foreach(string name in names)
        {
            var asset=await repo.GetAssetAsync(library.Id,name)??throw new InvalidOperationException("fixture not indexed");
            assets.Add(asset.Id,asset);
            var analyzed=await coordinator.AnalyzeAsync(library.Id,asset.Id,expectedCatalog:initial.CatalogIdentity,
                expectedRevision:asset.SourceRevision,includeBackgroundFingerprint:true);
            Require(analyzed.Status==SimilarityAnalysisStatus.Stored,"actual fixture analysis");
        }
        var source=assets.Values.Single(a=>a.RelativePath==sourceName);
        var ready=(await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(default);
        var backgroundReady=(await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id)).GetEvidence(default);
        Require(ready.Ready==names.Count&&backgroundReady.Analyzed==names.Count,"normal and background feature coverage");
        var wide=new SimilarityQueryPolicy(0,0,0,SimilarityCandidateSearch.MaxResults);
        var nearQuery=await coordinator.FindNearCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,wide);
        var near=nearQuery.Results??throw new InvalidOperationException("near query unavailable");
        var geometryPolicy=new SimilarityGeometryQueryPolicy(0,0,SimilarityCandidateSearch.MaxResults);
        var geometryQuery=await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,geometryPolicy);
        var geometry=geometryQuery.Results??throw new InvalidOperationException("geometry query unavailable");
        var preferredPolicy=geometryPolicy with{PreferTransformedHypotheses=true};
        var preferredQuery=await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,preferredPolicy);
        var preferred=preferredQuery.Results??throw new InvalidOperationException("preferred geometry query unavailable");
        var nearTail=(await coordinator.FindNearCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,wide,nearQuery)).Results
            ??throw new InvalidOperationException("near page unavailable");
        var geometryTail=(await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,geometryPolicy,geometryQuery)).Results
            ??throw new InvalidOperationException("geometry page unavailable");
        var preferredTail=(await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,preferredPolicy,preferredQuery)).Results
            ??throw new InvalidOperationException("preferred page unavailable");
        var background=(await coordinator.FindBackgroundCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,wide)).Results
            ??throw new InvalidOperationException("background query unavailable");
        Require(near.MatchCount>=alphaCount&&near.Candidates.Count==SimilarityCandidateSearch.MaxResults&&geometry.MatchCount>=alphaCount&&
            preferred.MatchCount==geometry.MatchCount&&background.MatchCount==opaqueCount,"known same-pixel and background expansion candidates");
        Require(near.MatchCount==alphaCount&&nearTail.SkippedCount==256&&nearTail.Candidates.Count==2&&!nearTail.HasMore&&
            near.Candidates.Concat(nearTail.Candidates).Select(c=>c.AssetId).SequenceEqual(
                assets.Values.Where(a=>a.RelativePath.StartsWith("alpha-",StringComparison.Ordinal)).Select(a=>a.Id).OrderBy(id=>id)),
            "independent full equal-distance file roster");
        Require(geometryTail.SkippedCount==256&&geometryTail.MatchCount==geometry.MatchCount&&!geometryTail.HasMore&&
            preferredTail.SkippedCount==256&&preferredTail.MatchCount==preferred.MatchCount&&!preferredTail.HasMore,
            "full geometry pages");
        var backgroundPolicy=wide with{Limit=64};
        var backgroundFirst=await coordinator.FindBackgroundCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,backgroundPolicy);
        Require(backgroundFirst.Results?.NextAfter is not null,"background cursor fixture");
        Require((await coordinator.FindNearCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,
            wide with{D64Radius=1},nearQuery)).Status==SimilarityVisualPairStatus.CatalogChanged,
            "cursor cannot silently change search policy");
        Require((await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,
            preferredPolicy,geometryQuery)).Status==SimilarityVisualPairStatus.CatalogChanged,
            "cursor cannot change presentation order");
        var pageSession=new SimilarityReviewSession(coordinator);
        pageSession.SetSource(new(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision));
        Require(await pageSession.SearchNearAsync(wide)==SimilarityRequestCompletion.Applied&&
            pageSession.SelectTarget(new(near.Candidates[0].AssetId,near.Candidates[0].SourceRevision)),
            "first-page target selected");
        Require(await pageSession.SearchNextAsync()==SimilarityRequestCompletion.Applied&&pageSession.State.Target is null&&
            !pageSession.SelectTarget(new(near.Candidates[0].AssetId,near.Candidates[0].SourceRevision))&&
            pageSession.SelectTarget(new(nearTail.Candidates[0].AssetId,nearTail.Candidates[0].SourceRevision)),
            "prior-page target rejected; later-page target accepted");
        pageSession.Close();
        var late=near.Candidates[64];
        Require(assets[late.AssetId].RelativePath.StartsWith("alpha-",StringComparison.Ordinal)&&
            late.Distances==new SimilarityDistances(0,0,0),"rank65 re-export fixture");
        // Keep all mode inputs/actions mounted at narrow high text scale.
        // The disclosure hides explanations, never search conditions.
        var originalScale=Lumine.Core.LumineVisualMetrics.TextScaleFactor;
        Lumine.Core.LumineVisualMetrics.ConfigureTextScaleFactor(2.25);
        App.RefreshScaledProductResources(Avalonia.Application.Current!);
        var narrowOwner=new Window{Width=640,Height=600,Content=new TextBlock{Text="narrow similarity smoke"}};
        narrowOwner.Show();
        var narrowReview=new SimilaritySearchDialog(narrowOwner,repo,
            new(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision),
            source.RelativePath,sync,sync.CatalogChangeVersion);
        var narrowWindow=narrowReview.WindowForSmoke;
        Task narrowShown=narrowReview.ShowAsync(narrowOwner);
        try
        {
            var namesOfInputs=new[]{"dHash64距離上限","pHash63距離上限","pHash255距離上限"};
            TextBox[] Inputs()=>narrowWindow.GetVisualDescendants().OfType<TextBox>()
                .Where(c=>namesOfInputs.Contains(AutomationProperties.GetName(c),StringComparer.Ordinal)).ToArray();
            bool FieldsStacked()
            {
                var inputs=Inputs();
                return inputs.Length==3&&inputs.All(c=>c.Bounds.Width>0)
                    && Grid.GetRow((StackPanel)inputs[0].Parent!)==0
                    && Grid.GetRow((StackPanel)inputs[1].Parent!)==1
                    && Grid.GetRow((StackPanel)inputs[2].Parent!)==2;
            }
            await Until(FieldsStacked,
                "narrow 225% hash inputs have distinct full-width rows");
            var modes=new[]{"類似画像を検索","派生画像を検索","変形仮説を優先して検索","完全重複候補を検索","背景違い候補を検索"};
            var buttons=narrowWindow.GetVisualDescendants().OfType<Button>().Where(b=>modes.Contains(b.Content as string,StringComparer.Ordinal)).ToArray();
            Require(buttons.Select(b=>b.Content as string).SequenceEqual(modes)
                && buttons[0].Classes.Contains("lumine-primary")&&buttons.Skip(1).All(b=>b.Classes.Contains("lumine-secondary")),
                "mode order and primary hierarchy preserved");
            var help=narrowWindow.GetVisualDescendants().OfType<Expander>().Single(e=>AutomationProperties.GetName(e)=="背景違い・変形仮説の詳しい説明");
            var header=help.Header as TextBlock??throw new InvalidOperationException("Disclosure header is not scalable text.");
            Require(Math.Abs(header.FontSize-LumineDesign.BodyFontSize)<0.01&&header.TextWrapping==TextWrapping.Wrap
                &&AutomationProperties.GetName(help)==header.Text,"disclosure header text scales and retains full automation name");
            Require(!help.IsExpanded&&narrowWindow.GetVisualDescendants().OfType<TextBlock>().Any(c=>
                c.Text?.Contains("距離0は画素やバイト列の一致を証明しません",StringComparison.Ordinal)==true)
                &&narrowWindow.GetVisualDescendants().OfType<TextBlock>().Any(c=>
                c.Text?.Contains("変形仮説は派生の証明ではありません",StringComparison.Ordinal)==true),
                "default disclosure preserves essential search safety warnings");
            var distanceWarning=narrowWindow.GetVisualDescendants().OfType<TextBlock>().Single(c=>
                c.Text?.Contains("距離0は画素やバイト列の一致を証明しません",StringComparison.Ordinal)==true);
            Require(distanceWarning.TextWrapping==Avalonia.Media.TextWrapping.Wrap
                && Math.Abs(distanceWarning.FontSize-LumineDesign.BodyFontSize)<0.01
                && distanceWarning.Bounds.Height>distanceWarning.FontSize*2
                && distanceWarning.Bounds.Width<=narrowWindow.Bounds.Width,
                "long distance warning wraps fully at narrow text scale");
            Inputs()[0].BringIntoView();
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            capture(narrowWindow,"similarity-search-narrow-text225");
            help.IsExpanded=true;
            await Until(()=>narrowWindow.GetVisualDescendants().OfType<TextBlock>().Any(c=>
                c.Text?.Contains("透過画像と不透明画像の間",StringComparison.Ordinal)==true)
                &&narrowWindow.GetVisualDescendants().OfType<TextBlock>().Any(c=>
                c.Text?.Contains("検索元を回転・反転・切り抜いた仮説",StringComparison.Ordinal)==true),
                "disclosure retains both complete explanations");
            help.IsExpanded=false;
            foreach(var input in Inputs())input.Text="0";
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var narrowList=narrowWindow.GetVisualDescendants().OfType<ListBox>().Single(c=>AutomationProperties.GetName(c)=="画像候補");
            await Until(()=>narrowList.Items.Count==64&&buttons[0].IsEnabled,"narrow selected candidate fixture search");
            narrowList.SelectedIndex=0;
            await Until(()=>narrowList.GetVisualDescendants().OfType<ListBoxItem>().Any(item=>item.IsSelected),"narrow selected row realized");
            var selectedRow=SelectedRow(narrowList);
            selectedRow.BringIntoView();
            await Task.Delay(20);
            double narrowContrast=SelectedContrast(narrowList,LumineDesign.InteractionSelectedColor);
            var selectedLabel=selectedRow.GetVisualDescendants().OfType<TextBlock>()
                .Single(c=>c.Text==selectedRow.Content?.ToString());
            Require(Math.Abs(selectedLabel.FontSize-LumineDesign.BodyFontSize)<0.01
                && selectedLabel.TextWrapping==TextWrapping.Wrap&&selectedLabel.MaxLines==3
                &&selectedLabel.TextTrimming==TextTrimming.CharacterEllipsis
                &&AutomationProperties.GetName(selectedLabel)==selectedLabel.Text
                &&Equals(ToolTip.GetTip(selectedLabel),selectedLabel.Text),
                "selected candidate scales and long labels keep full accessible/tooltip text");
            capture(narrowWindow,"similarity-selected-narrow-text225");
            Console.WriteLine(FormattableString.Invariant($"[similarity-selected-contrast] narrow225={narrowContrast:F3}:1; rowFont={selectedLabel.FontSize:F1}; disclosureFont={header.FontSize:F1}"));
            var firstRow=narrowList.Items[0]?.ToString();
            Require(selectedRow.Focus(NavigationMethod.Tab,KeyModifiers.None),"narrow scaled candidate keyboard focus");
            selectedRow.RaiseEvent(new KeyEventArgs{RoutedEvent=InputElement.KeyDownEvent,Key=Key.Down});
            await Until(()=>narrowList.SelectedIndex==1,"narrow scaled list keyboard navigation");
            var nextNarrow=narrowWindow.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string=="次の候補ページ");
            Require(nextNarrow.IsEnabled,"narrow scaled pagination available");
            nextNarrow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>nextNarrow.IsEnabled&&narrowList.Items.Count==64&&narrowList.Items[0]?.ToString()!=firstRow
                &&narrowList.SelectedIndex==-1,"narrow scaled list pagination retains selection semantics");
            Console.WriteLine("[similarity-search-hierarchy] narrow 225% inputs, mode order, concise warnings, full disclosure verified");
        }
        finally
        {
            await narrowReview.DisposeAsync();await narrowShown;narrowOwner.Close();
            Lumine.Core.LumineVisualMetrics.ConfigureTextScaleFactor(originalScale);
            App.RefreshScaledProductResources(Avalonia.Application.Current!);
        }
        var owner=new Window{Width=1000,Height=850,Content=new TextBlock{Text="candidate limit UI smoke"}};
        owner.Show();
        var review=new SimilaritySearchDialog(owner,repo,new(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision),
            source.RelativePath,sync,sync.CatalogChangeVersion);
        var window=review.WindowForSmoke;Task shown=review.ShowAsync(owner);
        try
        {
            await Until(()=>window.IsVisible&&window.GetVisualDescendants().OfType<Button>().Any(),"dialog not mounted");
            Button ButtonFor(string text)=>window.GetVisualDescendants().OfType<Button>().Single(b=>b.Content as string==text);
            var choice=window.GetVisualDescendants().OfType<ComboBox>().Single(c=>AutomationProperties.GetName(c)=="類似候補の表示上限");
            var ordinary=ButtonFor("類似画像を検索");var derived=ButtonFor("派生画像を検索");
            var transformed=ButtonFor("変形仮説を優先して検索");var bg=ButtonFor("背景違い候補を検索");
            var exactSearch=ButtonFor("完全重複候補を検索");var verify=ButtonFor("実バイト照合");var next=ButtonFor("次の候補ページ");
            var list=window.GetVisualDescendants().OfType<ListBox>().Single(c=>AutomationProperties.GetName(c)=="画像候補");
            bool HasText(string text)=>window.GetVisualDescendants().OfType<TextBlock>().Any(t=>t.Text?.Contains(text,StringComparison.Ordinal)==true);
            string[] Rows()=>list.Items.Select(x=>x?.ToString()??"").ToArray();
            string[] Paths(IEnumerable<long> ids)=>ids.Select(id=>assets[id].RelativePath).ToArray();
            async Task<string[]> Search(Button button,string[] expected,int limit,long matches)
            {
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                int count=Math.Min(limit,expected.Length);
                await Until(()=>button.IsEnabled&&list.Items.Count==count,"search not completed");
                var rows=Rows();
                Require(rows.Select((r,i)=>r.StartsWith(expected[i]+"  | ",StringComparison.Ordinal)).All(x=>x),"ordered display/label parity");
                Require(HasText($"候補 {matches}件 / 表示 1～{count}位（{count}件）"),"exact match/returned counts");
                Require(list.SelectedIndex==-1&&!verify.IsEnabled&&next.IsEnabled==(matches>count),"new near-family state cleared selection and bounded paging");
                return rows;
            }
            foreach(string name in new[]{"dHash64距離上限","pHash63距離上限","pHash255距離上限"})
                window.GetVisualDescendants().OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==name).Text="0";
            Require(choice.SelectedItem is 64&&list.Items.Count==0,"64 default and no automatic search");
            Require(HasText("指定した上限のいずれか1つを満たせば候補です")&&
                HasText("距離0は画素やバイト列の一致を証明しません"),"explicit OR and non-identity explanation");
            var expectedNear=Paths(near.Candidates.Concat(nearTail.Candidates).Select(c=>c.AssetId));
            var first=await Search(ordinary,expectedNear,64,near.MatchCount);
            choice.SelectedIndex=1;
            Require(choice.SelectedItem is 128&&Rows().SequenceEqual(first),"selection cannot implicitly rerun existing search");
            var expanded=await Search(ordinary,expectedNear,128,near.MatchCount);
            Require(expanded.Take(64).SequenceEqual(first)&&expanded[64].StartsWith(assets[late.AssetId].RelativePath+"  | ",StringComparison.Ordinal),"prefix and rank65 recovery");
            list.SelectedIndex=64;await Until(()=>verify.IsEnabled,"rank65 available for explicit review");
            verify.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>verify.IsEnabled&&HasText("ファイルのバイト列は異なります。"),"same-pixel metadata variant must not be exact bytes");
            choice.SelectedIndex=2;
            Require(choice.SelectedItem is SimilarityCandidateSearch.MaxResults,"256 upper bound");
            var all=await Search(ordinary,expectedNear,SimilarityCandidateSearch.MaxResults,near.MatchCount);
            Require(all.Take(expanded.Length).SequenceEqual(expanded)&&all.Length==SimilarityCandidateSearch.MaxResults&&HasText("続きがあります"),
                "expanded evidence stays identical and explicitly reports continuation");
            list.BringIntoView();await Task.Delay(40);capture(window,"similarity-expanded-candidate-review");
            async Task NextPage(string[] expected,int skipped,int limit,bool preferredMode=false)
            {
                int count=Math.Min(limit,expected.Length-skipped);
                Require(next.IsEnabled,"page must be available");
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await Until(()=>ordinary.IsEnabled&&list.Items.Count==count&&next.IsEnabled==(skipped+count<expected.Length),"next page completion");
                Require(Rows().Select((r,i)=>r.StartsWith(expected[skipped+i]+"  | ",StringComparison.Ordinal)).All(x=>x)&&
                    HasText($"表示 {skipped+1}～{skipped+count}位（{count}件）")&&
                    list.SelectedIndex==-1&&!verify.IsEnabled,"page order/range and old selection cleared");
                if(preferredMode)Require(HasText("変形仮説を優先（"),"preference retained on continuation");
            }
            list.SelectedIndex=0;await Until(()=>verify.IsEnabled,"previous page target selected");
            choice.SelectedIndex=0; // Only a fresh search applies this edited limit.
            await NextPage(expectedNear,256,256);
            Require(list.Items.Count==2,"rank257 and rank258 accessible with frozen page policy");
            list.SelectedIndex=0;await Until(()=>verify.IsEnabled,"later page target selectable");
            verify.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>verify.IsEnabled&&HasText("ファイルのバイト列は異なります。"),"later candidate remains byte-distinct");

            async Task AssertExpanded(Button button,string[] expected,long matches,bool isPreferred=false)
            {
                choice.SelectedIndex=0;
                var small=await Search(button,expected,64,matches);
                choice.SelectedIndex=2;
                var wideRows=await Search(button,expected,SimilarityCandidateSearch.MaxResults,matches);
                Require(wideRows.Take(64).SequenceEqual(small),"default prefix and evidence unchanged");
                if(matches>256)await NextPage(expected,256,256,isPreferred);
            }
            await AssertExpanded(derived,Paths(geometry.Candidates.Concat(geometryTail.Candidates).Select(c=>c.AssetId)),geometry.MatchCount);
            await AssertExpanded(transformed,Paths(preferred.Candidates.Concat(preferredTail.Candidates).Select(c=>c.AssetId)),preferred.MatchCount,true);
            var expectedBackground=Paths(background.Candidates.Select(c=>c.AssetId));
            await AssertExpanded(bg,expectedBackground,background.MatchCount);
            choice.SelectedIndex=0;await Search(bg,expectedBackground,64,background.MatchCount);
            await NextPage(expectedBackground,64,64);
            choice.SelectedIndex=2;
            exactSearch.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(()=>exactSearch.IsEnabled&&list.Items.Count==64&&next.IsEnabled,"exact paging unaffected by expanded near setting");
            var exactRows=new List<string>(Rows());
            for(int offset=64;offset<alphaCount;offset+=64)
            {
                next.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                int expectedPage=Math.Min(64,alphaCount-offset);
                bool more=offset+expectedPage<alphaCount;
                await Until(()=>exactSearch.IsEnabled&&list.Items.Count==expectedPage&&next.IsEnabled==more,
                    "exact paging retained");
                exactRows.AddRange(Rows());
            }
            Require(exactRows.Count==alphaCount&&exactRows.Distinct().Count()==alphaCount,"exact pages retain full distinct roster");
            choice.SelectedIndex=0;
            Require((await Search(ordinary,expectedNear,64,near.MatchCount)).SequenceEqual(first),"ordinary default restored byte for byte");
            choice.SelectedIndex=2;await Search(ordinary,expectedNear,SimilarityCandidateSearch.MaxResults,near.MatchCount);
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(default)==ready&&
                (await repo.LoadSimilarityBackgroundSnapshotAsync(library.Id)).GetEvidence(default)==backgroundReady,"queries leave catalog evidence unchanged");
            list.SelectedIndex=64;await Until(()=>verify.IsEnabled,"expanded selection before watcher event");
            long before=sync.CatalogChangeVersion;File.Delete(Path.Combine(images,assets[late.AssetId].RelativePath));
            await Until(()=>sync.CatalogChangeVersion!=before&&list.Items.Count==0&&!verify.IsEnabled,"watcher invalidates expanded result and action");
            Require(!next.IsEnabled,"watcher clears pagination cursor");
            Require(await repo.GetAssetAsync(library.Id,assets[late.AssetId].RelativePath) is null,"expanded target deleted");
            Require((await coordinator.FindNearCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,wide,nearQuery)).Status==
                SimilarityVisualPairStatus.CatalogChanged,"old near cursor rejects changed snapshot independently of UI watcher");
            Require((await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,geometryPolicy,geometryQuery)).Status==
                SimilarityVisualPairStatus.CatalogChanged,"old geometry cursor rejects changed snapshot");
            Require((await coordinator.FindBackgroundCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,backgroundPolicy,backgroundFirst)).Status==
                SimilarityVisualPairStatus.CatalogChanged,"old background cursor rejects changed snapshot");
            Console.WriteLine("[similarity-843-candidate-limit-mounted] PASS default64, explicit128/256, rank65 byte distinction, near/geometry/background parity, exact paging and watcher invalidate; bounded cursor pages and frozen policy");
        }
        finally
        {
            await review.DisposeAsync();await shown;owner.Close();
        }
    }
}
