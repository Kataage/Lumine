using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class GenerationMetadataDiscoverySmoke
{
    private static void Require(bool ok, string detail)
    { if (!ok) throw new InvalidOperationException("Generation discovery #825: " + detail); }

    internal static async Task RunAsync(string tempRoot)
    {
        string root=Path.Combine(tempRoot,"generation-discovery-825");
        Directory.CreateDirectory(root);
        string enabledRoot=Path.Combine(root,"enabled"), disabledRoot=Path.Combine(root,"disabled");
        Directory.CreateDirectory(enabledRoot); Directory.CreateDirectory(disabledRoot);
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Discovery",enabledRoot);
        var off=await repo.RegisterLibraryAsync("Disabled",disabledRoot);
        Require(await repo.SetLibraryEnabledAsync(off.Id,false),"disable library");
        var modified=new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        const string fast="win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string hash="sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        async Task<SourceStamp> Add(long libraryId,string path,string? identity)
        {
            await repo.UpsertAssetsAsync(libraryId,[new AssetUpsert(path,128,modified)]);
            var asset=await repo.GetAssetAsync(libraryId,path)??throw new InvalidOperationException();
            var stamp=new SourceStamp(libraryId,asset.Id,asset.SourceRevision,asset.FileSize,asset.ModifiedAtUtc.UtcDateTime.Ticks,identity);
            if(identity is not null)
                Require(await repo.UpdateTechnicalMetadataAsync(libraryId,asset.Id,asset.SourceRevision,asset.FileSize,
                    stamp.ModifiedUtcTicks,new AssetTechnicalMetadata(8,8,8,8,false,"png",identity)),"technical identity");
            return stamp;
        }
        static MetadataDocument Missing(SourceStamp stamp)=>new(GenerationMetadataVersions.ContractVersion,
            GenerationMetadataVersions.ParserVersion,stamp,"png",MetadataFamily.Unknown,MetadataStatus.Missing,[],[],[],[],[],null,null);
        var current=await Add(library.Id,"current.png",fast);
        Require(await repo.StoreGenerationMetadataAsync(Missing(current)),"current negative cache");
        var ready=await Add(library.Id,"new.jpg",fast);
        var noIdentity=await Add(library.Id,"waiting.webp",null);
        var hashOnly=await Add(library.Id,"hash.png",hash);
        var unsupported=await Add(library.Id,"other.gif",fast);
        var disabled=await Add(off.Id,"off.png",fast);
        var stale=await Add(library.Id,"stale.png",fast);
        Require(await repo.StoreGenerationMetadataAsync(Missing(stale)),"initial stale fixture");
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("stale.png",129,modified.AddSeconds(1))]);
        var changed=await repo.GetAssetAsync(library.Id,"stale.png")??throw new InvalidOperationException();
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id,changed.Id,changed.SourceRevision,changed.FileSize,
            changed.ModifiedAtUtc.UtcDateTime.Ticks,new AssetTechnicalMetadata(8,8,8,8,false,"png",fast)),"new revision identity");
        var future=await Add(library.Id,"future.png",fast);
        Require(await repo.StoreGenerationMetadataAsync(Missing(future)),"initial future fixture");
        await using(var connection=await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command=connection.CreateCommand();
            command.CommandText="UPDATE asset_generation_metadata SET parser_version=parser_version+1 WHERE asset_id=$id";
            command.Parameters.AddWithValue("$id",future.AssetId);
            Require(await command.ExecuteNonQueryAsync()==1,"future version injection");
        }
        var invalid=await Add(library.Id,"invalid.png",fast);
        Require(await repo.StoreGenerationMetadataAsync(Missing(invalid) with {Status=MetadataStatus.Invalid}),"invalid cache");
        long horizon=await repo.GetGenerationMetadataDiscoveryHorizonAsync();
        Require(horizon==invalid.AssetId,"initial high water");
        var late=await Add(library.Id,"late.png",fast);
        var all=new List<GenerationMetadataDiscoveryItem>();
        int scanned=0,cached=0,offCount=0,unsupportedCount=0,conflicts=0,pages=0;
        long cursor=0;
        while(true)
        {
            var page=await repo.DiscoverGenerationMetadataAsync(cursor,horizon,2);
            Require(page.Scanned<=2&&page.NextAfterId>cursor&&page.NextAfterId<=horizon,"bounded advancing cursor");
            Require(page.Scanned==page.Current+page.Disabled+page.Unsupported+page.Conflicting+page.Items.Count,"partition");
            scanned+=page.Scanned;cached+=page.Current;offCount+=page.Disabled;unsupportedCount+=page.Unsupported;
            conflicts+=page.Conflicting;all.AddRange(page.Items);cursor=page.NextAfterId;pages++;
            if(page.Completed)break;
            Require(pages<10,"finite sweep");
        }
        Require(scanned==9&&cached==2&&offCount==1&&unsupportedCount==1&&conflicts==1,"classification totals");
        Require(all.Select(x=>x.Source.AssetId).SequenceEqual(new[]{ready.AssetId,noIdentity.AssetId,hashOnly.AssetId,stale.AssetId}),"ordered candidates, no late ID");
        Require(all.Select(x=>x.Kind).SequenceEqual(new[]{GenerationMetadataDiscoveryKind.NeedsExtraction,GenerationMetadataDiscoveryKind.NeedsIdentity,
            GenerationMetadataDiscoveryKind.NeedsIdentity,GenerationMetadataDiscoveryKind.NeedsExtraction}),"readiness classification");
        Require(all[^1].Source.Revision==changed.SourceRevision&&all[^1].Source.Size==129,"new source stamp");
        // Exercise the real scoped repository API on both query paths; counters
        // partition only matching rows, cursor still covers all global rows.
        foreach(int limit in new[]{1,2,8,128})
        foreach(long scope in new[]{library.Id,off.Id,long.MaxValue})
        {
            long after=0;
            int visited=0,matched=0,pagesChecked=0;
            var found=new List<GenerationMetadataDiscoveryItem>();
            while(true)
            {
                var global=await repo.DiscoverScopedGenerationMetadataAsync(scope,after,horizon,limit,false);
                var window=await repo.DiscoverScopedGenerationMetadataAsync(scope,after,horizon,limit,true);
                Require(global.NextAfterId==window.NextAfterId&&global.Completed==window.Completed&&
                    global.Scanned==window.Scanned&&global.Current==window.Current&&global.Disabled==window.Disabled&&
                    global.Unsupported==window.Unsupported&&global.Conflicting==window.Conflicting&&
                    global.Items.SequenceEqual(window.Items)&&window.Matched<=window.Scanned,
                    "scoped repository page equality");
                visited+=window.Scanned;matched+=window.Matched;found.AddRange(window.Items);
                Require(++pagesChecked<=10,"scoped finite");
                if(window.Completed)break;
                Require(window.NextAfterId>after,"scoped cursor advances");
                after=window.NextAfterId;
            }
            Require(visited==9&&matched==(scope==library.Id?8:scope==off.Id?1:0)&&
                found.SequenceEqual(all.Where(x=>x.Source.LibraryId==scope)),"scoped total and candidates");
        }
        Console.WriteLine("[metadata-827-scoped-repository] both paths exact classification, bounded cursor, active/disabled/empty and late horizon");
        Require(await repo.StoreGenerationMetadataAsync(Missing(ready)),"cache newly processed");
        Require(await repo.RemoveAssetAsync(library.Id,"waiting.webp"),"remove deferred");
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("current.png",130,modified.AddSeconds(2))]);
        var next=await repo.DiscoverGenerationMetadataAsync(0,await repo.GetGenerationMetadataDiscoveryHorizonAsync());
        Require(next.Completed&&next.Items.Any(x=>x.Source.AssetId==late.AssetId)&&
            next.Items.Any(x=>x.Source.AssetId==current.AssetId&&x.Kind==GenerationMetadataDiscoveryKind.NeedsIdentity)&&
            next.Items.All(x=>x.Source.AssetId!=ready.AssetId&&x.Source.AssetId!=noIdentity.AssetId),"next sweep catches low ID changes and late arrival");
        // Independently observed source stamp: no technical dimensions or extra identity
        // row are fabricated. Synthetic repository test; caller handle checks are separate.
        var unvisited=await Add(library.Id,"unvisited.png",null);
        var observed=unvisited with {Identity=fast};
        Require(!await repo.StoreGenerationMetadataAsync(Missing(observed)),"ordinary store still requires technical stamp");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(observed),"wrong.png"),"wrong path refused");
        Require(await repo.StoreDiscoveredGenerationMetadataAsync(Missing(observed),"unvisited.png"),"independent guarded store");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(observed),"unvisited.png"),"duplicate independent store refused");
        Require((await repo.GetGenerationMetadataAsync(observed))?.Status==MetadataStatus.Missing,"independent cache read");
        var untouched=await repo.GetAssetAsync(library.Id,"unvisited.png");
        Require(untouched is not null&&untouched.SourceIdentity is null&&untouched.Width is null&&untouched.Height is null,
            "technical metadata untouched");
        var independentPage=await repo.DiscoverGenerationMetadataAsync(unvisited.AssetId-1,unvisited.AssetId);
        Require(independentPage.Current==1&&independentPage.Items.Count==0,"current independent row skipped");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(hashOnly with {Identity=fast}),"hash.png"),
            "current technical hash cannot be replaced by unverified fast identity");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(disabled),"off.png"),"disabled commit rejected");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(unsupported),"other.gif"),"unsupported commit rejected");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(future),"future.png"),"future version refused");
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("future.png",129,modified.AddSeconds(1))]);
        var futureChanged=await repo.GetAssetAsync(library.Id,"future.png")??throw new InvalidOperationException();
        var futureStamp=new SourceStamp(library.Id,futureChanged.Id,futureChanged.SourceRevision,futureChanged.FileSize,
            futureChanged.ModifiedAtUtc.UtcDateTime.Ticks,fast);
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(futureStamp),"future.png"),"future cache preserved even on newer source");
        // Later Viewer probe must not silently authorize an old independent cache
        // when it sees a different identity at the same stat/revision.
        const string different="win-fileid-v1:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id,unvisited.AssetId,unvisited.Revision,unvisited.Size,
            unvisited.ModifiedUtcTicks,new AssetTechnicalMetadata(8,8,8,8,false,"png",different)),"later technical probe");
        Require(await repo.GetGenerationMetadataAsync(observed) is null,"conflicting technical stamp hides independent cache");
        var mismatch=await repo.DiscoverGenerationMetadataAsync(unvisited.AssetId-1,unvisited.AssetId);
        Require(mismatch.Conflicting==1&&mismatch.Items.Count==0,"same revision identity conflict deferred");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(observed),"unvisited.png"),"conflicting technical stamp rejects write");
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("unvisited.png",129,modified.AddSeconds(1))]);
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(observed),"unvisited.png"),"late old revision rejected");
        var newer=await repo.GetAssetAsync(library.Id,"unvisited.png")??throw new InvalidOperationException();
        var newerStamp=new SourceStamp(library.Id,newer.Id,newer.SourceRevision,newer.FileSize,newer.ModifiedAtUtc.UtcDateTime.Ticks,different);
        Require(await repo.StoreDiscoveredGenerationMetadataAsync(Missing(newerStamp),"unvisited.png"),"new revision independent commit");
        Require(await repo.RemoveAssetAsync(library.Id,"unvisited.png"),"delete independent asset");
        Require(!await repo.StoreDiscoveredGenerationMetadataAsync(Missing(newerStamp),"unvisited.png"),"late deleted commit rejected");
        Console.WriteLine("[metadata-825-independent] independent stamp atomic storage, current skip, technical conflict, path/disabled/future/stale/delete guards passed");
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        try { _=await repo.DiscoverGenerationMetadataAsync(0,horizon,2,cancel.Token);throw new InvalidOperationException("cancel ignored"); }
        catch(OperationCanceledException){}
        try { _=await repo.DiscoverGenerationMetadataAsync(0,horizon,129);throw new InvalidOperationException("unbounded limit accepted"); }
        catch(ArgumentOutOfRangeException){}
        Console.WriteLine("[metadata-825-discovery] bounded horizon, current negatives, identity defer, stale revision, future conflict, disabled/unsupported, late arrivals, deletion and cancellation passed");
    }
}
