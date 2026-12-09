using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class SavedSearchQuerySmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Saved search #835 query: " + detail);
    }

    internal static async Task RunAsync(string parent)
    {
        string root = Path.Combine(parent,"smart-query-835");
        string first = Path.Combine(root,"first"), second = Path.Combine(root,"second");
        Directory.CreateDirectory(first); Directory.CreateDirectory(second);
        var db = new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await db.InitializeAsync();
        var repo = new LibraryRepository(db);
        var lib = await repo.RegisterLibraryAsync("first",first);
        var foreign = await repo.RegisterLibraryAsync("second",second);
        var now = new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        string[] paths = ["pick_%/match-a.png","pick_%/match-b.png","pick_%/manual.png",
            "other/match-c.png","pick_%/pending.png","pick_%/missing.png"];
        await repo.UpsertAssetsAsync(lib.Id, paths.Select((path,i) =>
            new AssetUpsert(path,100+i,now.AddSeconds(i%2))).ToArray());
        await repo.UpsertAssetsAsync(foreign.Id,[new AssetUpsert(paths[0],100,now)]);
        var assets = new List<AssetInfo>();
        foreach(string path in paths)
            assets.Add((await repo.GetAssetAsync(lib.Id,path))!);
        for(int i=0;i<assets.Count;i++)
            await repo.SetUserMetadataAsync(lib.Id,assets[i].Id,new(Rating:i%2==0?4:2,
                Favorite:i%2==0,Notes:i==2?"manual note":"日本語",
                Tags:i==2?["manual","共通"]:["共通"],StatusLabel:i%2==0?"Ready":"Review",ColorLabel:"Blue"));
        var origin = new MetadataProvenance("png","parameters",33);
        const string identity = "win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        for(int i=0;i<assets.Count;i++)
        {
            if(i==4)continue; // pending
            var a=assets[i];
            var stamp=new SourceStamp(lib.Id,a.Id,a.SourceRevision,a.FileSize,a.ModifiedAtUtc.UtcTicks,identity);
            var document=new MetadataDocument(GenerationMetadataVersions.ContractVersion,GenerationMetadataVersions.ParserVersion,
                stamp,"png",i==5?MetadataFamily.Unknown:MetadataFamily.A1111Compatible,
                i==5?MetadataStatus.Missing:MetadataStatus.Recognized,[],[],
                i==5?[]:[new("flat",ProjectionScope.DeclaredFlat,i==2?"8":"7",null,null,null,null,null,null,
                    [new("positive","日本語 café",origin),new("negative","blur",origin)],[],[],[])],[],[],null,null);
            Require(await repo.StoreDiscoveredGenerationMetadataAsync(document,a.RelativePath),"store metadata");
            Require(await repo.PublishGenerationSearchAsync(stamp,a.RelativePath)==GenerationSearchPublishOutcome.Published,"publish metadata");
        }
        var basis=new AssetQuery("match",["共通"],FolderPathPrefix:"pick_%")
        {
            Generation=new GenerationSearchQuery([[new(GenerationSearchField.Seed,"7"),
                new(GenerationSearchField.Negative,"noise",Exclude:true)]]),
            GenerationCoverage=GenerationSearchCoverage.Current
        };
        var baseline=await repo.GetOrderedAssetIdsAsync(lib.Id,basis);
        Require(baseline.ToHashSet().SetEquals([assets[0].Id,assets[1].Id]),"basis fixture");
        long id=(await repo.CreateSavedSearchAsync(lib.Id,"saved",basis)).Id!.Value;
        var scope=(await repo.OpenSavedSearchScopeAsync(lib.Id,id))!;
        var saved=new AssetQuery {SavedSearch=scope};
        Require(!scope.HasPhysicalOverrides,"empty physical override snapshot");
        Require(await repo.CountAssetsAsync(lib.Id,saved)==baseline.Count,"empty override direct count");
        var initialPage=await repo.GetAssetPageAsync(lib.Id,saved,1);
        Require(initialPage.Items.Count==1&&initialPage.Items[0].Id==baseline[0],"empty override page");
        var initialRanks=await repo.GetAssetIndicesAsync(lib.Id,saved,assets.Select(x=>x.Id).ToArray());
        Require(initialRanks.Count==baseline.Count&&baseline.Select((asset,index)=>initialRanks[asset]==index).All(x=>x),
            "empty override rank");
        await using(var connection=await db.OpenConnectionAsync(CancellationToken.None))
        {
            var anchors=await LibraryRepository.ChooseSavedSearchExecutionAnchorsAsync(connection,lib.Id,scope,CancellationToken.None);
            Require(anchors is {Count:1} && anchors[0].Field==GenerationSearchField.Seed,
                "bounded seed candidate selected for positive+NOT");
        }
        Require((await repo.GetOrderedAssetIdsAsync(lib.Id,saved)).ToHashSet().SetEquals(baseline),"initial membership");
        var changes=await repo.SetSavedSearchOverridesAsync(lib.Id,id,1,[
            new(assets[1].Id,assets[1].SourceRevision,SavedSearchDisposition.Exclude),
            new(assets[2].Id,assets[2].SourceRevision,SavedSearchDisposition.Include),
            new(assets[4].Id,assets[4].SourceRevision,SavedSearchDisposition.Include)]);
        Require(changes.Revision==2,"override fixture");
        Require(await repo.CountAssetsAsync(lib.Id,saved)==0,"stale revision fail closed");
        Require(!await repo.IsSavedSearchScopeCurrentAsync(lib.Id,scope),"stale diagnostic");
        scope=(await repo.OpenSavedSearchScopeAsync(lib.Id,id))!;
        saved=saved with {SavedSearch=scope};
        Require(scope.HasPhysicalOverrides,"physical override snapshot");
        Require(await repo.IsSavedSearchScopeCurrentAsync(lib.Id,scope) &&
            !await repo.IsSavedSearchScopeCurrentAsync(foreign.Id,scope),"scope current and foreign diagnostic");
        var expected=new HashSet<long>{assets[0].Id,assets[2].Id,assets[4].Id};
        Require((await repo.GetOrderedAssetIdsAsync(lib.Id,saved)).ToHashSet().SetEquals(expected),"manual include/exclude including pending");
        Require(await repo.CountAssetsAsync(foreign.Id,saved)==0,"foreign scope");
        Require(await repo.CountAssetsAsync(lib.Id,saved with {SearchText="manual",RequiredTags=["manual"],MinRating=4,
            FolderPathPrefix="pick_%",Generation=new GenerationSearchQuery([[new(GenerationSearchField.Seed,"8")]]),
            GenerationCoverage=GenerationSearchCoverage.Current})==1,"outer text/tag/rating/folder/typed parameter isolation");
        Require(await repo.CountAssetsAsync(lib.Id,saved with {GenerationCoverage=GenerationSearchCoverage.AwaitingMetadata})==1,"pending outer scope");
        foreach(var sort in Enum.GetValues<AssetSortOrder>())
        {
            var ordinary=new AssetQuery(SortOrder:sort);
            var order=(await repo.GetOrderedAssetIdsAsync(lib.Id,ordinary)).Where(expected.Contains).ToArray();
            var query=saved with {SortOrder=sort};
            Require(await repo.CountAssetsAsync(lib.Id,query)==order.Length,"count "+sort);
            Require((await repo.GetOrderedAssetIdsAsync(lib.Id,query)).SequenceEqual(order),"order "+sort);
            var collected=new List<long>();
            AssetQueryCursor? cursor=null;
            do
            {
                var page=await repo.GetAssetPageAsync(lib.Id,query,1,cursor);
                collected.AddRange(page.Items.Select(x=>x.Id));
                cursor=page.NextCursor;
            }while(cursor is not null);
            Require(collected.SequenceEqual(order),"keyset "+sort);
            var ranks=await repo.GetAssetIndicesAsync(lib.Id,query,assets.Select(x=>x.Id).ToArray());
            Require(ranks.Count==order.Length&&order.Select((asset,index)=>ranks[asset]==index).All(x=>x),"rank "+sort);
        }
        // One OR arm is NOT-only, so a candidate set based on the other
        // arm would silently lose legitimate matches. It must fall back.
        var notOnlyBasis=new AssetQuery
        {
            Generation=new GenerationSearchQuery([
                [new(GenerationSearchField.Seed,"8")],
                [new(GenerationSearchField.Negative,"noise",Exclude:true)]])
        };
        long notId=(await repo.CreateSavedSearchAsync(lib.Id,"not-only arm",notOnlyBasis)).Id!.Value;
        var notScope=(await repo.OpenSavedSearchScopeAsync(lib.Id,notId))!;
        await using(var connection=await db.OpenConnectionAsync(CancellationToken.None))
            Require(await LibraryRepository.ChooseSavedSearchExecutionAnchorsAsync(connection,lib.Id,notScope,CancellationToken.None)
                is null,"NOT-only OR arm must not be pruned");
        Require((await repo.GetOrderedAssetIdsAsync(lib.Id,new AssetQuery{SavedSearch=notScope}))
            .SequenceEqual(await repo.GetOrderedAssetIdsAsync(lib.Id,notOnlyBasis)),"NOT-only fallback parity");

        // Physical source change invalidates the include without changing
        // folder revision. Metadata/normal predicates then decide membership.
        await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert(paths[2],200,now.AddMinutes(1))]);
        expected.Remove(assets[2].Id);
        Require((await repo.GetOrderedAssetIdsAsync(lib.Id,saved)).ToHashSet().SetEquals(expected),"stale source ignored");
        // Outer sort is independent; nested scopes cannot be persisted.
        try {await repo.CreateSavedSearchAsync(lib.Id,"nested",saved);throw new InvalidOperationException("nested accepted");}
        catch(ArgumentException){}
        using var canceled=new CancellationTokenSource();canceled.Cancel();
        try {await repo.CountAssetsAsync(lib.Id,saved,canceled.Token);throw new InvalidOperationException("expected cancellation");}
        catch(OperationCanceledException){}
        Require(await repo.CountAssetsAsync(lib.Id,saved)==expected.Count,"cancel retry");
        Require((await repo.DeleteSavedSearchAsync(lib.Id,id,2)).Revision==3,"delete");
        Require(await repo.CountAssetsAsync(lib.Id,saved)==0&&await repo.OpenSavedSearchScopeAsync(lib.Id,id) is null,"deleted closed");
        Require(!await repo.IsSavedSearchScopeCurrentAsync(lib.Id,scope),"deleted diagnostic");
        Require((await repo.UndoDeleteSavedSearchAsync(lib.Id,id,3)).Revision==4,"restore");
        Require(await repo.CountAssetsAsync(lib.Id,saved)==0,"old scope not revived");
        var reopened=(await repo.OpenSavedSearchScopeAsync(lib.Id,id))!;
        Require(await repo.CountAssetsAsync(lib.Id,saved with {SavedSearch=reopened})==expected.Count,"fresh scope restored");
        // Removing the final physical rows changes revision and enables
        // direct-basis again. Stale source rows are still physical rows
        // until explicitly cleared, so they cannot enable this shortcut.
        var currentManual=(await repo.GetAssetAsync(lib.Id,paths[2]))!;
        var cleared=await repo.SetSavedSearchOverridesAsync(lib.Id,id,4,[
            new(assets[1].Id,assets[1].SourceRevision,SavedSearchDisposition.Automatic),
            new(currentManual.Id,currentManual.SourceRevision,SavedSearchDisposition.Automatic),
            new(assets[4].Id,assets[4].SourceRevision,SavedSearchDisposition.Automatic)]);
        Require(cleared.Revision==5,"clear last physical overrides");
        Require(await repo.CountAssetsAsync(lib.Id,saved with {SavedSearch=reopened})==0,"old override scope stale");
        var directAgain=(await repo.OpenSavedSearchScopeAsync(lib.Id,id))!;
        Require(!directAgain.HasPhysicalOverrides,"direct route after last override cleared");
        var directQuery=saved with {SavedSearch=directAgain};
        Require((await repo.GetOrderedAssetIdsAsync(lib.Id,directQuery)).SequenceEqual(await repo.GetOrderedAssetIdsAsync(lib.Id,basis)),
            "cleared override direct parity");
        Require(await repo.CountAssetsAsync(lib.Id,directQuery)==await repo.CountAssetsAsync(lib.Id,basis),"cleared override count");
        Console.WriteLine("[smart-835-query] current typed/ordinary membership, manual pending, outer filters, all sorts/count/page/rank, stale/foreign/delete, cancel passed");
        Console.WriteLine("[smart-835-direct-basis] empty snapshot, stale revision, final override clear, exact page/count/rank passed");
    }
}
