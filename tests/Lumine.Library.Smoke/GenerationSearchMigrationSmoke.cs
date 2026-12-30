using System.Globalization;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class GenerationSearchMigrationSmoke
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException("Generation search #831 migration: "+detail);
    }

    private static async Task ExecuteAsync(LibraryDatabase db,string sql)
    {
        await using var c=await db.OpenConnectionAsync(CancellationToken.None);
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> ScalarAsync(LibraryDatabase db,string sql)
    {
        await using var c=await db.OpenConnectionAsync(CancellationToken.None);
        await using var cmd=c.CreateCommand();cmd.CommandText=sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync(),CultureInfo.InvariantCulture)??"";
    }

    internal static async Task RunAsync(string tempRoot)
    {
        string root=Path.Combine(tempRoot,"generation-search-831");Directory.CreateDirectory(root);
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Legacy generation search",root);
        var modified=new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        const string relative="legacy.png";
        const string identity="win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert(relative,128,modified)]);
        var asset=await repo.GetAssetAsync(library.Id,relative)??throw new InvalidOperationException();
        SourceStamp stamp=new(library.Id,asset.Id,asset.SourceRevision,asset.FileSize,asset.ModifiedAtUtc.UtcDateTime.Ticks,identity);
        var origin=new MetadataProvenance("png","parameters",33);
        var doc=new MetadataDocument(GenerationMetadataVersions.ContractVersion,GenerationMetadataVersions.ParserVersion,
            stamp,"png",MetadataFamily.A1111Compatible,MetadataStatus.Recognized,[],[],
            [new("flat",ProjectionScope.DeclaredFlat,"18446744073709551615",null,null,null,null,null,null,
                [new("positive",new string('a',8192)+"日本語",origin)],[],[],[])],[],[],null,null);
        Require(await repo.StoreDiscoveredGenerationMetadataAsync(doc,relative),"store existing cache");
        await repo.SetUserMetadataAsync(library.Id,asset.Id,new(Rating:4,Favorite:true,Notes:"keep",Tags:["共通"]),CancellationToken.None);
        // Produce an exact v12 shape from the real migration chain, leaving all
        // source/user data intact. No handcrafted alternate legacy schema.
        await ExecuteAsync(db,"""
            DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DROP TABLE asset_similarity_background_signature;
            DROP TABLE asset_similarity_signature;
            DROP TABLE saved_search_catalog_identity;
            DROP TABLE saved_search_override;
            DROP TABLE saved_search;
            DROP TABLE generation_search_value;
            DROP TABLE generation_search_stage;
            DROP TABLE generation_search_term;
            DROP TABLE generation_search_document;
            DELETE FROM schema_migrations WHERE version>=13;
            """);
        string envelopeSql="SELECT cache_revision||':'||storage_encoding||':'||hex(document) FROM asset_generation_metadata";
        string before=await ScalarAsync(db,envelopeSql);
        Require(before.Length>10,"legacy payload present");
        // Inject a late DDL conflict. The earlier CREATE TABLE/INDEX operations
        // and the migration history row must all roll back together.
        await ExecuteAsync(db,"CREATE TABLE generation_search_term(conflict INTEGER);");
        try{await db.InitializeAsync();throw new InvalidOperationException("migration should fail");}
        catch(SqliteException){}
        Require(await ScalarAsync(db,"SELECT max(version) FROM schema_migrations")=="12","failed migration history");
        Require(await ScalarAsync(db,"SELECT count(*) FROM sqlite_master WHERE name='generation_search_document'")=="0","partial DDL rolled back");
        Require(await ScalarAsync(db,envelopeSql)==before,"failed migration preserves blob");
        await ExecuteAsync(db,"DROP TABLE generation_search_term;");
        LibraryDatabase.ClearPools();
        db=new LibraryDatabase(db.DatabasePath);
        await db.InitializeAsync();await db.InitializeAsync();
        repo=new LibraryRepository(db);
        Require(await ScalarAsync(db,"SELECT max(version) FROM schema_migrations")=="18","v12 upgrade through v18");
        Require(await ScalarAsync(db,envelopeSql)==before,"byte-exact cache retained");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_document")=="0","no startup backfill");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term")=="0","no startup dictionary");
        var metadata=await repo.GetUserMetadataAsync(library.Id,asset.Id);
        Require(metadata is {Rating:4,Favorite:true,Notes:"keep"}&&metadata.Tags is ["共通"],"user metadata retained");
        var cached=await repo.GetDiscoveredGenerationMetadataEntryAsync(stamp,relative);
        Require(cached?.Document.Stages.Single().SeedDecimal=="18446744073709551615","cached typed values retained");
        long horizon=await repo.GetGenerationMetadataDiscoveryHorizonAsync();
        var pending=await repo.DiscoverGenerationSearchAsync(0,horizon,1);
        Require(pending.Completed&&pending.Scanned==1&&pending.Items.Count==1&&pending.Items[0].Source==stamp,"pending envelope discovery");
        // Actual repository publication from the retained cache, not manual SQL.
        var pump=new GenerationSearchProjectionPump(repo);
        Require((await pump.RunSliceAsync(()=>false)).Status==GenerationSearchSliceStatus.Paused,"foreground pause");
        var slice=await pump.RunSliceAsync(()=>true);
        Require(slice.Status==GenerationSearchSliceStatus.SweepCompleted&&slice.Published==1,"pump publishes existing cache");
        var restart=new GenerationSearchProjectionPump(repo);
        Require((await restart.RunSliceAsync(()=>true)).Attempted==0,"restart skips current");
        Require(await repo.PublishGenerationSearchAsync(stamp,relative)==GenerationSearchPublishOutcome.Unchanged,"no-op");
        var currentPage=await repo.DiscoverGenerationSearchAsync(0,horizon,1);
        Require(currentPage.Current==1&&currentPage.Items.Count==0&&currentPage.Completed,"current discovery");
        // Prove the current path does not decode payload. Corrupt only a
        // disposable fixture, then restore exact bytes in the same DB.
        await ExecuteAsync(db,"CREATE TABLE test_payload AS SELECT document FROM asset_generation_metadata; UPDATE asset_generation_metadata SET document=X'00';");
        try
        {
            Require(await repo.PublishGenerationSearchAsync(stamp,relative)==GenerationSearchPublishOutcome.Unchanged,"envelope-only no-op");
            Require((await repo.DiscoverGenerationSearchAsync(0,horizon,1)).Current==1,"envelope-only discovery");
        }
        finally
        {
            await ExecuteAsync(db,"UPDATE asset_generation_metadata SET document=(SELECT document FROM test_payload); DROP TABLE test_payload;");
        }
        Require(await ScalarAsync(db,envelopeSql)==before,"exact fixture restored");
        Require(await repo.PublishGenerationSearchAsync(stamp,"wrong.png")==GenerationSearchPublishOutcome.Rejected,"wrong path");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_value")=="2","positive and seed values");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term WHERE value='18446744073709551615'")=="1","uint64 literal");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_stage WHERE associated=1 AND complete=1")=="1","scope");
        var refreshed=doc with {Stages=[doc.Stages[0] with {Prompts=[new("positive","cafe\u0301",origin),new("positive","café",origin),new("positive","",origin),new("positive","character-only",origin,0)]}]};
        Require(await repo.RefreshDiscoveredGenerationMetadataAsync(refreshed,relative,cached!.CacheRevision),"refresh cache");
        Require((await repo.DiscoverGenerationSearchAsync(0,horizon,1)).Items.Count==1,"refresh rediscovered");
        await ExecuteAsync(db,"CREATE TRIGGER reject_search_observation BEFORE INSERT ON generation_search_value BEGIN SELECT RAISE(ABORT,'injected observation failure'); END;");
        try{await repo.PublishGenerationSearchAsync(stamp,relative);throw new InvalidOperationException("expected publication failure");}
        catch(SqliteException){}
        Require(await ScalarAsync(db,"SELECT cache_revision FROM generation_search_document")==cached.CacheRevision.ToString(CultureInfo.InvariantCulture),"rollback old envelope");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term WHERE value='café'")=="0","rollback dictionary");
        await ExecuteAsync(db,"DROP TRIGGER reject_search_observation;");
        int checks=0;
        Require(await repo.PublishGenerationSearchAsync(stamp,relative,canRun:()=>++checks<4)==GenerationSearchPublishOutcome.Paused,"pause before write");
        Require(await ScalarAsync(db,"SELECT cache_revision FROM generation_search_document")==cached.CacheRevision.ToString(CultureInfo.InvariantCulture),"pause retains old projection");
        Require(await repo.PublishGenerationSearchAsync(stamp,relative)==GenerationSearchPublishOutcome.Published,"replace");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_value")=="4","duplicate observation/empty value preserved");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term WHERE value='café'")=="1","NFC intern");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term WHERE value='character-only'")=="0","character excluded");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term WHERE value=''")=="1","empty observation");
        await ExecuteAsync(db,"UPDATE generation_search_document SET projection_version=99;");
        Require(await repo.PublishGenerationSearchAsync(stamp,relative)==GenerationSearchPublishOutcome.Rejected,"future projection protected");
        Require((await repo.DiscoverGenerationSearchAsync(0,horizon,1)).Conflicting==1,"future projection discovery");
        await ExecuteAsync(db,"UPDATE generation_search_document SET projection_version=1;");
        try{await ExecuteAsync(db,"DELETE FROM generation_search_term WHERE value='café';");throw new InvalidOperationException("dangling term allowed");}
        catch(SqliteException){}
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_value")=="4","reference retained");
        long termHorizon=await repo.GetGenerationSearchTermHorizonAsync();
        int removed=0;long termAfter=0;
        while(termAfter<termHorizon)
        {
            var collected=await repo.CollectGenerationSearchTermsAsync(termAfter,termHorizon,1);
            Require(collected.Visited<=1&&collected.NextAfterId>termAfter,"bounded term cursor");
            removed+=collected.Deleted;termAfter=collected.NextAfterId;
        }
        Require(removed==1&&await ScalarAsync(db,"SELECT count(*) FROM generation_search_term")=="3","live terms retained, old prompt collected");
        Require(await repo.RemoveAssetAsync(library.Id,relative,CancellationToken.None),"delete asset");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_document")=="0","document cascade");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_stage")=="0","stage cascade");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_value")=="0","observation cascade");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term")=="3","dictionary retained for GC");
        Require(await ScalarAsync(db,"SELECT count(*) FROM pragma_foreign_key_check")=="0","no dangling references");
        var finalGc=await repo.CollectGenerationSearchTermsAsync(0,await repo.GetGenerationSearchTermHorizonAsync());
        Require(finalGc.Completed&&finalGc.Deleted==3,"deleted asset terms collected");
        // Exercise real bounded dictionary GC, including a foreground
        // signal after the first deletion but before the next/commit.
        await ExecuteAsync(db,"""
            WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<257)
            INSERT INTO generation_search_term(value) SELECT 'gc-fixture-'||i FROM seq;
            """);
        long gcHorizon=await repo.GetGenerationSearchTermHorizonAsync();
        int gcChecks=0;
        // 3 gcChecks before/after acquisition of the writer transaction,
        // 128 row gcChecks, first delete check, then pause before second.
        var paused=await repo.CollectGenerationSearchTermsAsync(0,gcHorizon,128,canRun:()=>++gcChecks<133);
        Require(gcChecks==133&&paused.Paused&&!paused.Completed&&paused.NextAfterId==0&&paused.Deleted==0&&
            await ScalarAsync(db,"SELECT count(*) FROM generation_search_term;")=="257","foreground rollback and cursor retained");
        await ExecuteAsync(db,"INSERT INTO generation_search_term(value) VALUES('gc-fixture-late');");
        long gcAfter=0;int gcPages=0,gcVisited=0,gcDeleted=0;
        while(gcAfter<gcHorizon)
        {
            var page=await repo.CollectGenerationSearchTermsAsync(gcAfter,gcHorizon);
            Require(!page.Paused&&page.Visited<=128&&page.NextAfterId>gcAfter,"bounded GC resume");
            gcAfter=page.NextAfterId;gcPages++;gcVisited+=page.Visited;gcDeleted+=page.Deleted;
        }
        Require(gcPages==3&&gcVisited==257&&gcDeleted==257&&
            await ScalarAsync(db,"SELECT count(*) FROM generation_search_term WHERE value='gc-fixture-late';")=="1","fixed horizon and late term retained");
        using(var stop=new CancellationTokenSource())
        {
            long lateHorizon=await repo.GetGenerationSearchTermHorizonAsync();
            int phases=0;
            try
            {
                await repo.CollectGenerationSearchTermsAsync(0,lateHorizon,token:stop.Token,
                    canRun:()=>{if(++phases==6)stop.Cancel();return true;});
                throw new InvalidOperationException("cancelled GC returned");
            }
            catch(OperationCanceledException){}
            Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term;")=="1","GC cancellation rollback before commit");
            var late=await repo.CollectGenerationSearchTermsAsync(0,lateHorizon);
            Require(late.Completed&&late.Deleted==1,"next sweep collects late term");
        }
        Console.WriteLine("[metadata-831-gc-pause] PASS foreground/cancellation rollback, 257 terms across 3 pages, late horizon and resume");
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("pending.png",128,modified),new AssetUpsert("unsupported.gif",128,modified)]);
        Require((await repo.DiscoverGenerationSearchAsync(0,horizon,1)).Completed,"fixed horizon excludes late IDs");
        long nextHorizon=await repo.GetGenerationMetadataDiscoveryHorizonAsync();
        var firstPage=await repo.DiscoverGenerationSearchAsync(0,nextHorizon,1);
        var secondPage=await repo.DiscoverGenerationSearchAsync(firstPage.NextAfterId,nextHorizon,1);
        Require(firstPage.Scanned==1&&secondPage.Scanned==1&&secondPage.Completed&&
            firstPage.AwaitingCache+secondPage.AwaitingCache==1&&firstPage.Unsupported+secondPage.Unsupported==1,
            "bounded global cursor and pending cache/unsupported separation");
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        try{await repo.DiscoverGenerationSearchAsync(0,nextHorizon,1,cancelled.Token);throw new InvalidOperationException("cancel ignored");}
        catch(OperationCanceledException){}

        Console.WriteLine("[metadata-831-migration] PASS v12->v13 rollback/reopen, unchanged cache/user data, pending projection, guarded publication/rollback/refresh, reference integrity");
    }
}
