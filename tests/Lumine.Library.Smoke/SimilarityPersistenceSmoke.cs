using Lumine.Core.Similarity;
using Lumine.Library;

internal static class SimilarityPersistenceSmoke
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException("#843 persistence: "+detail);
    }
    internal static async Task RunAsync(string tempRoot)
    {
        string root=Path.Combine(tempRoot,"similarity-persistence");
        string images=Path.Combine(root,"images"),otherImages=Path.Combine(root,"other");
        Directory.CreateDirectory(images);Directory.CreateDirectory(otherImages);
        string path=Path.Combine(root,"catalog.db");
        var db=new LibraryDatabase(path);
        await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Similarity",images);
        var foreign=await repo.RegisterLibraryAsync("Foreign",otherImages);
        var now=new DateTimeOffset(2026,12,10,0,0,0,TimeSpan.Zero);
        // Catalog-only fixtures; no real source identity or decoder claim.
        await repo.UpsertAssetsAsync(library.Id,Enumerable.Range(1,6).Select(i=>new AssetUpsert($"{i}.png",100+i,now)).ToArray());
        await repo.UpsertAssetsAsync(foreign.Id,[new AssetUpsert("1.png",101,now)]);
        const string identity="ntfs-usn:0000000000000001:0000000000000002";
        async Task<SimilaritySourceStamp> Stamp(long lib,string name)
        {
            var a=await repo.GetAssetAsync(lib,name)??throw new InvalidOperationException("missing fixture");
            Require(await repo.UpdateTechnicalMetadataAsync(lib,a.Id,a.SourceRevision,a.FileSize,a.ModifiedAtUtc.UtcDateTime.Ticks,
                new AssetTechnicalMetadata(128,128,128,128,false,"png",identity)),"technical fixture");
            return await repo.GetSimilaritySourceStampAsync(lib,a.Id)??throw new InvalidOperationException("missing stamp");
        }
        var a=await Stamp(library.Id,"1.png");var b=await Stamp(library.Id,"2.png");
        var c=await Stamp(library.Id,"3.png");var d=await Stamp(library.Id,"4.png");
        var e=await Stamp(library.Id,"5.png");var x=await Stamp(foreign.Id,"1.png");
        var zero=new SimilarityFingerprint(0,0,0,0,0,0);
        Require(await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,zero),"source stored");
        Require(await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero),"candidate stored");
        Require(await repo.StoreSimilaritySignatureAsync(c,SimilaritySignatureStatus.Unsupported,null),"unsupported stored");
        Require(await repo.StoreSimilaritySignatureAsync(d,SimilaritySignatureStatus.Invalid,null),"invalid stored");
        Require(await repo.StoreSimilaritySignatureAsync(x,SimilaritySignatureStatus.Ready,zero),"foreign stored");
        Require(!await repo.StoreSimilaritySignatureAsync(b with{LibraryId=foreign.Id},SimilaritySignatureStatus.Ready,zero),"foreign write rejected");
        Require(!await repo.StoreSimilaritySignatureAsync(b with{CatalogIdentity=new string('A',32)},SimilaritySignatureStatus.Ready,zero),"catalog write rejected");
        Require(!await repo.StoreSimilaritySignatureAsync(b with{RelativePath="wrong.png"},SimilaritySignatureStatus.Ready,zero),"path write rejected");
        Require(!await repo.StoreSimilaritySignatureAsync(b with{RootPath=otherImages},SimilaritySignatureStatus.Ready,zero),"root write rejected");
        var high=new SimilarityFingerprint(ulong.MaxValue,ulong.MaxValue>>1,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue>>1);
        Require(await repo.StoreSimilaritySignatureAsync(e,SimilaritySignatureStatus.Ready,high),"unsigned high bits");
        var snapshot=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(snapshot.CatalogIdentity==a.CatalogIdentity&&snapshot.TotalAssets==6&&snapshot.Ready==3&&
            snapshot.Unsupported==1&&snapshot.Invalid==1&&snapshot.Unknown==1&&!snapshot.AllReady,"coverage");
        var found=snapshot.Search(a.AssetId,new(0,0,0,64));
        Require(found.MatchCount==1&&found.Candidates.Single().AssetId==b.AssetId,"scope and self exclusion");
        var all=snapshot.Search(a.AssetId,new(64,63,255,64));
        Require(all.MatchCount==2&&all.Candidates[^1].Distances==new SimilarityDistances(64,63,255),"48-byte codec roundtrip");
        var evidence=snapshot.GetEvidence();
        Require(evidence==(await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence()&&
            snapshot.ContainsReadyRevision(a.AssetId,a.Revision)&&!snapshot.ContainsReadyRevision(a.AssetId,a.Revision+1),
            "stable snapshot evidence and revision");
        Require(await repo.StoreSimilaritySignatureAsync(x,SimilaritySignatureStatus.Ready,high),"foreign signature changed");
        Require(evidence==(await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(),"foreign library excluded from evidence");
        Require(await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,high),"same revision descriptor changed");
        var changedEvidence=(await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence();
        Require(changedEvidence.Ready==evidence.Ready&&changedEvidence.ReadyRowsSha256!=evidence.ReadyRowsSha256,
            "same-count descriptor change invalidates observation");
        Require(await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero),"restore fixture descriptor");
        Require(evidence==(await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(),"identical evidence restored");
        var relation=await repo.CreateReviewedSimilarityRelationAsync(a,b,"variation","manual review");
        Require(relation.Status==SimilarityRelationWriteStatus.Created&&relation.Receipt is not null,
            "guarded directed relation created");
        var receipt=relation.Receipt??throw new InvalidOperationException("missing receipt");
        var storedRelation=await repo.GetAssetRelationAsync(library.Id,receipt.RelationId);
        Require(storedRelation?.Parent.Id==a.AssetId&&storedRelation.Child.Id==b.AssetId&&
            storedRelation.RelationType=="variation"&&storedRelation.Note=="manual review","existing lineage model reused");
        Require((await repo.CreateReviewedSimilarityRelationAsync(a,b,"variation","do not overwrite")).Status==
            SimilarityRelationWriteStatus.AlreadyExists,"duplicate relation not overwritten");
        Require((await repo.CreateReviewedSimilarityRelationAsync(a,x,"variation",null)).Status==
            SimilarityRelationWriteStatus.CatalogChanged,"foreign relation rejected");
        Require((await repo.CreateReviewedSimilarityRelationAsync(a,b with{RelativePath="wrong.png"},"variation",null)).Status==
            SimilarityRelationWriteStatus.CatalogChanged,"review stamp path change rejected");
        var reverse=await repo.CreateReviewedSimilarityRelationAsync(b,a,"edit",null);
        Require(reverse.Status==SimilarityRelationWriteStatus.Created&&reverse.Receipt is not null,"explicit reverse direction");
        Require(!await repo.UndoReviewedSimilarityRelationAsync(receipt with{CatalogIdentity=new string('F',32)})&&
            !await repo.UndoReviewedSimilarityRelationAsync(receipt with{Note="different"}),"undo receipt guard");
        Require(await repo.UndoReviewedSimilarityRelationAsync(receipt)&&!await repo.UndoReviewedSimilarityRelationAsync(receipt)&&
            await repo.GetAssetRelationAsync(library.Id,receipt.RelationId) is null&&
            await repo.GetAssetRelationAsync(library.Id,reverse.Receipt!.RelationId) is not null,"exact undo preserves other relation");
        Require(await repo.UndoReviewedSimilarityRelationAsync(reverse.Receipt!),"reverse fixture cleanup");
        Require(evidence==(await repo.LoadSimilaritySnapshotAsync(library.Id)).GetEvidence(),"relations do not change search evidence");
        // Source update makes stored evidence stale. Detached old snapshot is
        // explicitly historical; callers must reload before any action.
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("2.png",999,now.AddSeconds(1))]);
        Require(!await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero),"stale publish rejected");
        Require((await repo.CreateReviewedSimilarityRelationAsync(a,b,"variation",null)).Status==
            SimilarityRelationWriteStatus.CatalogChanged,"stale revision relation rejected");
        Console.WriteLine("[similarity-843-relation] PASS explicit direction, transactional stamp guard, duplicate protection and exact undo");
        var reopened=new LibraryRepository(new LibraryDatabase(path));
        var fresh=await reopened.LoadSimilaritySnapshotAsync(library.Id);
        Require(fresh.Ready==2&&fresh.Unknown==2&&fresh.Search(a.AssetId,new(0,0,0,64)).MatchCount==0,"stale excluded on reopen");
        Require(fresh.GetEvidence()!=evidence&&!fresh.ContainsReadyRevision(b.AssetId,b.Revision),
            "catalog revision invalidates historical observation");
        Console.WriteLine("[similarity-843-observation] PASS stable evidence, cross-library isolation, same-count descriptor and revision changes");
        using(var stop=new CancellationTokenSource())
        {
            stop.Cancel();
            try{_ = await repo.LoadSimilaritySnapshotAsync(library.Id,stop.Token);throw new InvalidOperationException("cancel ignored");}
            catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        }
        // Unprobed-source technical discovery and signature are one atomic
        // transaction. Inject a failure after the technical row would be written.
        var unknown=await repo.GetAssetAsync(library.Id,"6.png")??throw new InvalidOperationException("missing unprobed fixture");
        var incomplete=await repo.GetSimilaritySourceForAnalysisAsync(library.Id,unknown.Id)
            ??throw new InvalidOperationException("missing incomplete stamp");
        Require(incomplete.Identity is null&&await repo.GetSimilaritySourceStampAsync(library.Id,unknown.Id) is null,
            "incomplete stamp is not publication evidence");
        Require(!await repo.AreSimilarityPairSourcesCurrentAsync(a,incomplete),
            "strict visual pair rejects missing identity");
        Require(await repo.AreExactPairCatalogStampsCurrentAsync(a,incomplete),
            "read-only encoded pair accepts original incomplete stamp");
        Require(!await repo.AreExactPairCatalogStampsCurrentAsync(a,incomplete with{RootPath=otherImages}),
            "incomplete pair root mismatch");
        var established=incomplete with{Identity=identity};
        Require(!await repo.AreExactPairCatalogStampsCurrentAsync(a,established),
            "transient observed identity cannot masquerade as persisted identity");
        var technical=new AssetTechnicalMetadata(128,128,128,128,false,"png",identity);
        Require(!await repo.StoreSimilaritySignatureAsync(established with{RootPath=otherImages},
            SimilaritySignatureStatus.Ready,zero,discoveredTechnical:technical),"discovery root mismatch");
        async Task Execute(string sql)
        {
            await using var conn=await db.OpenConnectionAsync(CancellationToken.None);
            await using var cmd=conn.CreateCommand();
            cmd.CommandText=sql;await cmd.ExecuteNonQueryAsync();
        }
        await Execute("CREATE TRIGGER reject_similarity_843 BEFORE INSERT ON asset_similarity_signature BEGIN SELECT RAISE(ABORT,'signature fault'); END;");
        try
        {
            try
            {
                _=await repo.StoreSimilaritySignatureAsync(established,SimilaritySignatureStatus.Ready,zero,
                    discoveredTechnical:technical);
                throw new InvalidOperationException("signature fault ignored");
            }
            catch(Microsoft.Data.Sqlite.SqliteException){}
            Require(await repo.GetSimilaritySourceStampAsync(library.Id,unknown.Id) is null,
                "technical identity rolled back after signature fault");
            Require((await repo.GetAssetAsync(library.Id,"6.png"))?.Width is null,
                "asset dimensions rolled back after signature fault");
            Require((await repo.LoadSimilaritySnapshotAsync(library.Id)).Ready==fresh.Ready,"no partial signature");
        }
        finally{await Execute("DROP TRIGGER reject_similarity_843;");}
        Require(await repo.StoreSimilaritySignatureAsync(established,SimilaritySignatureStatus.Ready,zero,
            discoveredTechnical:technical),"discovery retry commits both records");
        Require(await repo.GetSimilaritySourceStampAsync(library.Id,unknown.Id) is { } saved&&saved.Identity==identity&&
            (await repo.LoadSimilaritySnapshotAsync(library.Id)).Ready==fresh.Ready+1,"both records visible after commit");
        Require(!await repo.StoreSimilaritySignatureAsync(established,SimilaritySignatureStatus.Ready,zero,
            discoveredTechnical:technical),"concurrent/already established identity not replaced");
        Require(!await repo.AreExactPairCatalogStampsCurrentAsync(a,incomplete)&&
            await repo.AreExactPairCatalogStampsCurrentAsync(a,established),
            "concurrent technical publication invalidates incomplete observation");
        Console.WriteLine("[similarity-843-discovery] PASS incomplete scope, root guard, atomic rollback/retry and no overwrite");

        // Exact-size enumeration is independent of decoded signatures.
        // Separate library fixture preserves existing migration counts.
        string sizedRoot=Path.Combine(root,"size-candidates");
        Directory.CreateDirectory(sizedRoot);
        var sized=await repo.RegisterLibraryAsync("Exact size",sizedRoot);
        var batch=Enumerable.Range(0,300).Select(i=>new AssetUpsert(
            $"same-{i:D4}.png",777,now)).Concat([
                new AssetUpsert("different.png",778,now),
                new AssetUpsert("empty.png",0,now)]).ToArray();
        await repo.UpsertAssetsAsync(sized.Id,batch);
        await repo.UpsertAssetsAsync(foreign.Id,[new AssetUpsert("foreign-same.png",777,now)]);
        var query=await repo.GetAssetAsync(sized.Id,"same-0000.png")??throw new InvalidOperationException("missing size source");
        var expectedIds=new List<long>();
        for(int i=1;i<300;i++)
        {
            var item=await repo.GetAssetAsync(sized.Id,$"same-{i:D4}.png")
                ??throw new InvalidOperationException("missing size candidate");
            expectedIds.Add(item.Id);
        }
        expectedIds.Sort();
        Require(await repo.GetSimilaritySourceStampAsync(sized.Id,query.Id) is null,"size query needs no technical identity");
        var page=await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,query.Id,query.SourceRevision,64)
            ??throw new InvalidOperationException("missing exact size page");
        Require(page.TotalCandidates==299&&page.FileSize==777&&page.HasMore&&
            page.Candidates.Select(x=>x.AssetId).SequenceEqual(expectedIds.Take(64)),"first exact size page/count/scope");
        var enumerated=new List<long>();
        int pages=0;
        while(true)
        {
            Require(page.TotalCandidates==299&&page.Candidates.Count<=64&&
                page.Candidates.All(x=>x.SourceRevision>0),"bounded size page");
            enumerated.AddRange(page.Candidates.Select(x=>x.AssetId));pages++;
            if(!page.HasMore)break;
            Require(page.NextAfterAssetId.HasValue&&pages<10,"size cursor progress");
            page=await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,query.Id,
                query.SourceRevision,64,page.NextAfterAssetId!.Value)
                ??throw new InvalidOperationException("size continuation missing");
        }
        Require(pages==5&&enumerated.SequenceEqual(expectedIds)&&page.NextAfterAssetId is null,"full keyset oracle");
        var maxPage=await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,query.Id,query.SourceRevision,256);
        Require(maxPage is {HasMore:true}&&maxPage.Candidates.Count==256,"maximum bounded page");
        Require(await repo.GetExactSizeCandidatesAsync(new string('F',32),sized.Id,query.Id,query.SourceRevision) is null,
            "foreign catalog size query rejected");
        Require(await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,foreign.Id,query.Id,query.SourceRevision) is null,
            "foreign source size query rejected");
        Require(await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,query.Id,query.SourceRevision+1) is null,
            "wrong source revision rejected");
        var empty=await repo.GetAssetAsync(sized.Id,"empty.png")??throw new InvalidOperationException("missing empty source");
        Require((await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,empty.Id,empty.SourceRevision)) is
            {TotalCandidates:0,HasMore:false},"no same-size candidate");
        using(var stopSize=new CancellationTokenSource())
        {
            stopSize.Cancel();
            try
            {
                _=await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,query.Id,query.SourceRevision,token:stopSize.Token);
                throw new InvalidOperationException("size query cancellation ignored");
            }
            catch(OperationCanceledException) when(stopSize.IsCancellationRequested){}
        }
        await repo.UpsertAssetsAsync(sized.Id,[new AssetUpsert(query.RelativePath,778,now.AddSeconds(1))]);
        Require(await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,query.Id,query.SourceRevision) is null,
            "source update invalidates continuation");
        var latest=await repo.GetAssetAsync(sized.Id,query.RelativePath)??throw new InvalidOperationException("source disappeared");
        Require((await repo.GetExactSizeCandidatesAsync(a.CatalogIdentity,sized.Id,latest.Id,latest.SourceRevision)) is
            {TotalCandidates:1,HasMore:false},"updated source size");
        Console.WriteLine("[similarity-843-exact-size] PASS unprobed source, 299 candidates, five keyset pages, exact count, scope/revision, cancellation");

        var workPage=await repo.GetSimilarityPendingPageAsync(a.CatalogIdentity,library.Id,library.RootPath,limit:1)
            ??throw new InvalidOperationException("missing pending page");
        Require(workPage.Assets.Count==1&&workPage.Assets[0].AssetId==b.AssetId&&
            workPage.Assets[0].Revision>b.Revision&&!workPage.HasMore,"only stale signature selected, current statuses excluded");
        var firstWork=await repo.GetSimilarityPendingPageAsync(a.CatalogIdentity,sized.Id,sized.RootPath,limit:16)
            ??throw new InvalidOperationException("missing bounded page");
        Require(firstWork.Assets.Count==16&&firstWork.HasMore,"bounded pending lookahead");
        var nextWork=await repo.GetSimilarityPendingPageAsync(a.CatalogIdentity,sized.Id,sized.RootPath,
            firstWork.Assets[^1].AssetId,16)??throw new InvalidOperationException("missing pending continuation");
        Require(nextWork.Assets.Count==16&&nextWork.Assets[0].AssetId>firstWork.Assets[^1].AssetId,"ordered continuation");
        Require(await repo.GetSimilarityPendingPageAsync(a.CatalogIdentity,sized.Id,library.RootPath) is null&&
            await repo.GetSimilarityPendingPageAsync(new string('F',32),sized.Id,sized.RootPath) is null,
            "pending scope guards");
        Console.WriteLine("[similarity-843-pending-page] PASS stale/current distinction, bounded page, cursor, catalog/root guard");

        // Real v15 upgrade fixture: only remove the new derived table
        // and migration row. Preserve all prior tables, assets and identity.
        await using(var conn=await db.OpenConnectionAsync(CancellationToken.None))
        await using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DROP TABLE asset_similarity_background_signature; DROP TABLE asset_similarity_signature; DELETE FROM schema_migrations WHERE version>=16;";
            await cmd.ExecuteNonQueryAsync();
        }
        await db.InitializeAsync();
        var migrated=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(migrated.CatalogIdentity==a.CatalogIdentity&&migrated.TotalAssets==6&&migrated.Ready==0&&migrated.Unknown==6,
            "v15 upgrade empty cache, preserves catalog identity and assets");
        Console.WriteLine("[similarity-843-persistence] PASS guarded writes, canonical codec, scoped snapshot, coverage, stale/reopen, cancel and v15 migration");
    }
}
