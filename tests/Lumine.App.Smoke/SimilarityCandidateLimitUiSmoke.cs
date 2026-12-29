using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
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
        var near=(await coordinator.FindNearCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,wide)).Results
            ??throw new InvalidOperationException("near query unavailable");
        var geometry=(await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,
            new(0,0,SimilarityCandidateSearch.MaxResults))).Results??throw new InvalidOperationException("geometry query unavailable");
        var preferred=(await coordinator.FindGeometryCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,
            new SimilarityGeometryQueryPolicy(0,0,SimilarityCandidateSearch.MaxResults){PreferTransformedHypotheses=true})).Results
            ??throw new InvalidOperationException("preferred geometry query unavailable");
        var background=(await coordinator.FindBackgroundCandidatesAsync(initial.CatalogIdentity,library.Id,source.Id,source.SourceRevision,wide)).Results
            ??throw new InvalidOperationException("background query unavailable");
        Require(near.MatchCount>=alphaCount&&near.Candidates.Count==SimilarityCandidateSearch.MaxResults&&geometry.MatchCount>=alphaCount&&
            preferred.MatchCount==geometry.MatchCount&&background.MatchCount==opaqueCount,"known same-pixel and background expansion candidates");
        var late=near.Candidates[64];
        Require(assets[late.AssetId].RelativePath.StartsWith("alpha-",StringComparison.Ordinal)&&
            late.Distances==new SimilarityDistances(0,0,0),"rank65 re-export fixture");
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
                Require(HasText("候補 "+matches.ToString(CultureInfo.CurrentCulture)+"件 / 表示 "+count.ToString(CultureInfo.CurrentCulture)+"件"),"exact match/returned counts");
                Require(list.SelectedIndex==-1&&!verify.IsEnabled&&!next.IsEnabled,"new near-family state cleared selection and exact paging");
                return rows;
            }
            foreach(string name in new[]{"dHash64距離上限","pHash63距離上限","pHash255距離上限"})
                window.GetVisualDescendants().OfType<TextBox>().Single(t=>AutomationProperties.GetName(t)==name).Text="0";
            Require(choice.SelectedItem is 64&&list.Items.Count==0,"64 default and no automatic search");
            Require(HasText("指定した上限のいずれか1つを満たせば候補です")&&
                HasText("距離0は画素やバイト列の一致を証明しません"),"explicit OR and non-identity explanation");
            var expectedNear=Paths(near.Candidates.Select(c=>c.AssetId));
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
            Require(all.Take(expanded.Length).SequenceEqual(expanded)&&all.Length==SimilarityCandidateSearch.MaxResults&&HasText("（上位のみ）"),
                "expanded evidence stays identical and explicitly reports cap");
            list.BringIntoView();await Task.Delay(40);capture(window,"similarity-expanded-candidate-review");
            async Task AssertExpanded(Button button,string[] expected,long matches)
            {
                choice.SelectedIndex=0;
                var small=await Search(button,expected,64,matches);
                choice.SelectedIndex=2;
                var wideRows=await Search(button,expected,SimilarityCandidateSearch.MaxResults,matches);
                Require(wideRows.Take(64).SequenceEqual(small),"default prefix and evidence unchanged");
            }
            await AssertExpanded(derived,Paths(geometry.Candidates.Select(c=>c.AssetId)),geometry.MatchCount);
            await AssertExpanded(transformed,Paths(preferred.Candidates.Select(c=>c.AssetId)),preferred.MatchCount);
            await AssertExpanded(bg,Paths(background.Candidates.Select(c=>c.AssetId)),background.MatchCount);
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
            Require(await repo.GetAssetAsync(library.Id,assets[late.AssetId].RelativePath) is null,"expanded target deleted");
            Console.WriteLine("[similarity-843-candidate-limit-mounted] PASS default64, explicit128/256, rank65 byte distinction, near/geometry/background parity, exact paging and watcher invalidate");
        }
        finally
        {
            await review.DisposeAsync();await shown;owner.Close();
        }
    }
}
