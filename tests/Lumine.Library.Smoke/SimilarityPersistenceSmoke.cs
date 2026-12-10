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
        Require(all.MatchCount==2&&all.Candidates.Last().Distances==new SimilarityDistances(64,63,255),"48-byte codec roundtrip");
        // Source update makes stored evidence stale. Detached old snapshot is
        // explicitly historical; callers must reload before any action.
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("2.png",999,now.AddSeconds(1))]);
        Require(!await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero),"stale publish rejected");
        var reopened=new LibraryRepository(new LibraryDatabase(path));
        var fresh=await reopened.LoadSimilaritySnapshotAsync(library.Id);
        Require(fresh.Ready==2&&fresh.Unknown==2&&fresh.Search(a.AssetId,new(0,0,0,64)).MatchCount==0,"stale excluded on reopen");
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
        var established=incomplete with{Identity=identity};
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
        Console.WriteLine("[similarity-843-discovery] PASS incomplete scope, root guard, atomic rollback/retry and no overwrite");
        // Real v15 upgrade fixture: only remove the new derived table
        // and migration row. Preserve all prior tables, assets and identity.
        await using(var conn=await db.OpenConnectionAsync(CancellationToken.None))
        await using(var cmd=conn.CreateCommand())
        {
            cmd.CommandText="DROP TABLE asset_similarity_signature; DELETE FROM schema_migrations WHERE version=16;";
            await cmd.ExecuteNonQueryAsync();
        }
        await db.InitializeAsync();
        var migrated=await repo.LoadSimilaritySnapshotAsync(library.Id);
        Require(migrated.CatalogIdentity==a.CatalogIdentity&&migrated.TotalAssets==6&&migrated.Ready==0&&migrated.Unknown==6,
            "v15 upgrade empty cache, preserves catalog identity and assets");
        Console.WriteLine("[similarity-843-persistence] PASS guarded writes, canonical codec, scoped snapshot, coverage, stale/reopen, cancel and v15 migration");
    }
}
