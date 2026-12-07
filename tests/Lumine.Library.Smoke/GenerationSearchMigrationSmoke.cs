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
            DROP TABLE generation_search_value;
            DROP TABLE generation_search_stage;
            DROP TABLE generation_search_term;
            DROP TABLE generation_search_document;
            DELETE FROM schema_migrations WHERE version=13;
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
        Require(await ScalarAsync(db,"SELECT max(version) FROM schema_migrations")=="13","version13");
        Require(await ScalarAsync(db,envelopeSql)==before,"byte-exact cache retained");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_document")=="0","no startup backfill");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term")=="0","no startup dictionary");
        var metadata=await repo.GetUserMetadataAsync(library.Id,asset.Id);
        Require(metadata is {Rating:4,Favorite:true,Notes:"keep"}&&metadata.Tags.SequenceEqual(new[]{"共通"}),"user metadata retained");
        var cached=await repo.GetDiscoveredGenerationMetadataEntryAsync(stamp,relative);
        Require(cached?.Document.Stages.Single().SeedDecimal=="18446744073709551615","cached typed values retained");
        // Schema-level reference integrity: stage and observations cascade from
        // deleted cache, shared terms remain for later bounded GC.
        await ExecuteAsync(db,"""
            INSERT INTO generation_search_document
            SELECT g.asset_id,a.library_id,g.source_revision,g.source_size,g.source_modified_utc_ticks,
              g.source_identity,g.contract_version,g.parser_version,g.cache_revision,1,2,g.status
            FROM asset_generation_metadata g JOIN assets a ON a.id=g.asset_id;
            INSERT INTO generation_search_stage SELECT asset_id,0,1,1 FROM generation_search_document;
            INSERT INTO generation_search_term(value) VALUES('shared');
            INSERT INTO generation_search_value(asset_id,ordinal,field,role,term_id)
            SELECT d.asset_id,0,0,'',t.id FROM generation_search_document d CROSS JOIN generation_search_term t;
            """);
        try{await ExecuteAsync(db,"DELETE FROM generation_search_term;");throw new InvalidOperationException("dangling term allowed");}
        catch(SqliteException){}
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_value")=="1","reference retained");
        Require(await repo.RemoveAssetAsync(library.Id,relative,CancellationToken.None),"delete asset");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_document")=="0","document cascade");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_stage")=="0","stage cascade");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_value")=="0","observation cascade");
        Require(await ScalarAsync(db,"SELECT count(*) FROM generation_search_term")=="1","dictionary retained for GC");
        Require(await ScalarAsync(db,"SELECT count(*) FROM pragma_foreign_key_check")=="0","no dangling references");
        Console.WriteLine("[metadata-831-migration] PASS v12->v13 rollback/reopen, unchanged cache/user data, pending projection, reference integrity");
    }
}
