using Lumine.Core.Similarity;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class SimilarityBackgroundPersistenceSmoke
{
    private static void Require(bool ok,string why){if(!ok)throw new InvalidOperationException("background persistence: "+why);}
    internal static async Task RunAsync(string tempRoot)
    {
        var root=Path.Combine(tempRoot,"similarity-background");Directory.CreateDirectory(root);
        var images=Path.Combine(root,"images");var other=Path.Combine(root,"other");Directory.CreateDirectory(images);Directory.CreateDirectory(other);
        var path=Path.Combine(root,"catalog.db");var db=new LibraryDatabase(path);await db.InitializeAsync();var repo=new LibraryRepository(db);
        var lib=await repo.RegisterLibraryAsync("background",images);var foreign=await repo.RegisterLibraryAsync("foreign",other);
        var ts=new DateTimeOffset(2026,12,25,0,0,0,TimeSpan.Zero);
        await repo.UpsertAssetsAsync(lib.Id,Enumerable.Range(1,6).Select(i=>new AssetUpsert($"{i}.png",100+i,ts)).ToArray());
        await repo.UpsertAssetsAsync(foreign.Id,[new AssetUpsert("1.png",100,ts)]);
        const string ident="ntfs-usn:0000000000000001:0000000000000002";
        async Task<SimilaritySourceStamp> Stamp(long library,string name)
        {
            var a=await repo.GetAssetAsync(library,name)??throw new InvalidOperationException("missing fixture");
            Require(await repo.UpdateTechnicalMetadataAsync(library,a.Id,a.SourceRevision,a.FileSize,a.ModifiedAtUtc.UtcDateTime.Ticks,
                new AssetTechnicalMetadata(128,128,128,128,true,"png",ident)),"technical fixture");
            return await repo.GetSimilaritySourceStampAsync(library,a.Id)??throw new InvalidOperationException("missing stamp");
        }
        async Task Sql(string sql)
        {
            await using var c=await db.OpenConnectionAsync(CancellationToken.None);await using var cmd=c.CreateCommand();
            cmd.CommandText=sql;await cmd.ExecuteNonQueryAsync();
        }
        async Task<long> Count()
        {
            await using var c=await db.OpenConnectionAsync(CancellationToken.None);await using var cmd=c.CreateCommand();
            cmd.CommandText="SELECT count(*) FROM asset_similarity_background_signature";return Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        var a=await Stamp(lib.Id,"1.png");var b=await Stamp(lib.Id,"2.png");var c=await Stamp(lib.Id,"3.png");
        var d=await Stamp(lib.Id,"4.png");var e=await Stamp(lib.Id,"5.png");var x=await Stamp(foreign.Id,"1.png");
        var zero=new SimilarityFingerprint(0,0,0,0,0,0);
        var high=new SimilarityFingerprint(ulong.MaxValue,ulong.MaxValue>>1,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue>>1);
        var tied=new SimilarityFingerprint(0,high.P63,high.P255A,high.P255B,high.P255C,high.P255D);
        var opaque=new SimilarityBackgroundSignature(SimilarityBackgroundStatus.Opaque,null);
        var transparent=new SimilarityBackgroundSignature(SimilarityBackgroundStatus.Transparent,zero);
        var exactPolicy=new SimilarityQueryPolicy(0,0,0,64);
        async Task CompareSnapshots(LibraryRepository r,long library,params SimilaritySourceStamp[] queries)
        {
            var baseline=await r.LoadSimilarityBackgroundSnapshotAsync(library);
            var candidate=await r.LoadSimilarityBackgroundSnapshotCombinedCountForProbeAsync(library);
            Require(baseline.CatalogIdentity==candidate.CatalogIdentity&&baseline.LibraryId==candidate.LibraryId&&
                baseline.PrimaryReady==candidate.PrimaryReady&&baseline.Analyzed==candidate.Analyzed&&
                baseline.Unknown==candidate.Unknown&&baseline.Transparent==candidate.Transparent&&
                baseline.Opaque==candidate.Opaque,"combined-count snapshot coverage differs");
            SimilarityCandidateResult? Search(SimilarityBackgroundSnapshot snapshotToSearch,SimilaritySourceStamp stampToSearch)
            {
                try{return snapshotToSearch.Search(stampToSearch.AssetId,stampToSearch.Revision,exactPolicy);}
                catch(InvalidOperationException ex) when(ex.Message.Contains("unavailable or stale",StringComparison.Ordinal)){return null;}
            }
            foreach(var queryStamp in queries)
            {
                var firstResult=Search(baseline,queryStamp);var secondResult=Search(candidate,queryStamp);
                Require((firstResult is null)==(secondResult is null)&&(firstResult is null||firstResult.MatchCount==secondResult!.MatchCount&&
                    firstResult.Candidates.SequenceEqual(secondResult.Candidates)),"combined-count scoped ranks differ");
            }
        }

        Require(await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,high),"legacy primary");
        Require(await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero),"legacy black");
        Require(await repo.StoreSimilaritySignatureAsync(c,SimilaritySignatureStatus.Ready,tied),"legacy tied");
        Require(await repo.StoreSimilaritySignatureAsync(d,SimilaritySignatureStatus.Ready,zero),"legacy unknown");
        Require(await repo.StoreSimilaritySignatureAsync(e,SimilaritySignatureStatus.Unsupported,null),"unsupported");
        var primary=(await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence();
        // Recreate a real v16 catalog from known v17, without losing existing primary rows.
        await Sql("DROP TABLE asset_similarity_background_signature; DELETE FROM schema_migrations WHERE version=17;");
        await db.InitializeAsync();Require((await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence()==primary,"migration changed primary");
        var empty=await repo.LoadSimilarityBackgroundSnapshotAsync(lib.Id);
        Require(empty.PrimaryReady==4&&empty.Analyzed==0&&empty.Unknown==4&&await Count()==0,"migration must not backfill");
        await CompareSnapshots(repo,lib.Id,a,b,c,d);
        Require(await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,high,background:transparent),"transparent store");
        Require(await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero,background:opaque),"opaque store");
        Require(await repo.StoreSimilaritySignatureAsync(c,SimilaritySignatureStatus.Ready,tied,background:transparent),"tied store");
        Require(await repo.StoreSimilaritySignatureAsync(x,SimilaritySignatureStatus.Ready,zero,background:opaque),"foreign store");
        Require((await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence()==primary,"base rank input changed");
        var snap=await repo.LoadSimilarityBackgroundSnapshotAsync(lib.Id);
        Require(snap.CatalogIdentity==a.CatalogIdentity&&snap.LibraryId==lib.Id&&snap.PrimaryReady==4&&
            snap.Analyzed==3&&snap.Unknown==1&&snap.Transparent==2&&snap.Opaque==1,"coverage");
        Require(snap.Search(a.AssetId,a.Revision,exactPolicy).Candidates.Single().AssetId==b.AssetId,"forward supplement");
        Require(snap.Search(b.AssetId,b.Revision,exactPolicy).Candidates.Single().AssetId==a.AssetId,"reverse excludes all primary matches");
        Require(snap.Search(c.AssetId,c.Revision,exactPolicy).MatchCount==0,"already primary excluded");
        await CompareSnapshots(repo,lib.Id,a,b,c,d);
        try{_ =snap.Search(d.AssetId,d.Revision,exactPolicy);throw new InvalidOperationException("unknown query accepted");}
        catch(InvalidOperationException ex) when(ex.Message.Contains("unavailable",StringComparison.Ordinal)){}
        try{_ =snap.Search(a.AssetId,a.Revision+1,exactPolicy);throw new InvalidOperationException("stale query accepted");}
        catch(InvalidOperationException ex) when(ex.Message.Contains("stale",StringComparison.Ordinal)){}
        Require(!await repo.StoreSimilaritySignatureAsync(a with{CatalogIdentity=new string('A',32)},SimilaritySignatureStatus.Ready,high,background:transparent),"wrong catalog");
        Require(!await repo.StoreSimilaritySignatureAsync(a with{LibraryId=foreign.Id},SimilaritySignatureStatus.Ready,high,background:transparent),"wrong scope");
        Require(!await repo.StoreSimilaritySignatureAsync(a with{RelativePath="other.png"},SimilaritySignatureStatus.Ready,high,background:transparent),"wrong path");
        Require(!await repo.StoreSimilaritySignatureAsync(a with{RootPath=other},SimilaritySignatureStatus.Ready,high,background:transparent),"wrong root");
        // A legacy write with different primary bytes may not make the old alt eligible.
        Require(await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,zero),"changed primary");
        Require((await repo.LoadSimilarityBackgroundSnapshotAsync(lib.Id)).Analyzed==2,"primary fingerprint freshness");
        await CompareSnapshots(repo,lib.Id,a,b,c,d);
        Require(await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,high,background:transparent),"restore explicit paired write");
        // Inject sidecar failure after primary would have been updated; both must roll back.
        await Sql("CREATE TRIGGER background_test_fail BEFORE UPDATE ON asset_similarity_background_signature BEGIN SELECT RAISE(ABORT,'test rollback'); END;");
        bool rolled=false;
        try{_ =await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,zero,background:transparent);}
        catch(SqliteException){rolled=true;}
        Require(rolled&&(await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence()==primary,"atomic paired rollback");
        await Sql("DROP TRIGGER background_test_fail;");
        using(var cts=new CancellationTokenSource())
        {
            cts.Cancel();try{_ =await repo.StoreSimilaritySignatureAsync(a,SimilaritySignatureStatus.Ready,zero,cts.Token,background:transparent);
                throw new InvalidOperationException("cancel ignored");}
            catch(OperationCanceledException)when(cts.IsCancellationRequested){}
        }
        Require((await repo.LoadSimilaritySnapshotAsync(lib.Id)).GetEvidence()==primary,"cancel changed primary");
        // Replace the actual source catalog stamp, old supplemental row ineligible.
        await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert("2.png",999,ts.AddSeconds(1))]);
        Require(!await repo.StoreSimilaritySignatureAsync(b,SimilaritySignatureStatus.Ready,zero,background:opaque),"stale sidecar publication");
        var reopened=new LibraryRepository(new LibraryDatabase(path));
        var fresh=await reopened.LoadSimilarityBackgroundSnapshotAsync(lib.Id);
        Require(fresh.Analyzed==2&&fresh.Search(a.AssetId,a.Revision,exactPolicy).MatchCount==0,"reopen excludes stale");
        await CompareSnapshots(reopened,lib.Id,a,b,c,d);
        Require(await repo.SetLibraryEnabledAsync(lib.Id,false),"disable");
        try{_ =await repo.LoadSimilarityBackgroundSnapshotAsync(lib.Id);throw new InvalidOperationException("disabled accepted");}
        catch(InvalidOperationException ex)when(ex.Message.Contains("disabled",StringComparison.Ordinal)){}
        try{_ =await repo.LoadSimilarityBackgroundSnapshotCombinedCountForProbeAsync(lib.Id);throw new InvalidOperationException("disabled accepted by combined count");}
        catch(InvalidOperationException ex)when(ex.Message=="Library is unavailable or disabled."){}

        Require(await repo.SetLibraryEnabledAsync(lib.Id,true),"reenable");
        Require(await repo.RemoveAssetAsync(lib.Id,"1.png"),"delete asset");
        Require(await Count()==3,"delete cascades; remaining stale row retained as derived cache");
        Require((await repo.LoadSimilarityBackgroundSnapshotAsync(foreign.Id)).Analyzed==1,"foreign scope");
        Require((await repo.LoadSimilarityBackgroundSnapshotAsync(lib.Id)).Analyzed==1,"delete removed scope");
        await CompareSnapshots(repo,lib.Id,a,b,c,d);
        await CompareSnapshots(repo,foreign.Id,x);
        Console.WriteLine("[similarity-background-combined-count] PASS exact coverage and scoped ranks in empty/current/stale/reopen/delete/foreign states");
        Console.WriteLine("[similarity-background-persistence] PASS v16 upgrade, coverage, separate both directions, primary unchanged, stale/cross-library/delete, rollback and cancel");
    }
}
