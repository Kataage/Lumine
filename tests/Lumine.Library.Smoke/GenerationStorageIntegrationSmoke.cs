using Lumine.Core.GenerationMetadata;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class GenerationStorageIntegrationSmoke
{
    private static void Require(bool ok,string name)
    { if(!ok)throw new InvalidOperationException("Storage integration #823: "+name); }

    internal static async Task RunAsync(string tempRoot)
    {
        string root=Path.Combine(tempRoot,"generation-storage-823");
        Directory.CreateDirectory(root);
        string dbPath=Path.Combine(root,"catalog.db");
        var db=new LibraryDatabase(dbPath);
        await db.InitializeAsync();
        var rawRepo=new LibraryRepository(db,false);
        var library=await rawRepo.RegisterLibraryAsync("Storage 823",root);
        var modified=new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        const string relative="fixture.png";
        const string identity="win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        await rawRepo.UpsertAssetsAsync(library.Id,[new AssetUpsert(relative,128,modified)]);
        var asset=await rawRepo.GetAssetAsync(library.Id,relative)??throw new InvalidOperationException();
        SourceStamp stamp=new(library.Id,asset.Id,asset.SourceRevision,asset.FileSize,asset.ModifiedAtUtc.UtcDateTime.Ticks,identity);
        Require(await rawRepo.UpdateTechnicalMetadataAsync(library.Id,asset.Id,asset.SourceRevision,asset.FileSize,
            stamp.ModifiedUtcTicks,new AssetTechnicalMetadata(8,8,8,8,false,"png",identity)),"technical stamp");
        string positive=string.Concat(Enumerable.Repeat("日本語, varied prompt; ",512));
        var origin=new MetadataProvenance("png","parameters",33);
        var raw=new PngTextEntry("parameters",positive,"tEXt",33,false,"","");
        var stage=new GenerationStage("flat",ProjectionScope.DeclaredFlat,"18446744073709551615",28,5.5,
            "Euler",null,8,8,[new PromptValue("positive",positive,origin)],[],[],[]);
        MetadataDocument doc=new(1,1,stamp,"png",MetadataFamily.A1111Compatible,MetadataStatus.Recognized,[raw],[],[stage],[],[],null,null);
        Require(await rawRepo.StoreGenerationMetadataAsync(doc),"initial raw write");

        async Task<(byte[] Bytes,long Encoding,long Revision)> ReadRow()
        {
            await using var connection=await db.OpenConnectionAsync(CancellationToken.None);
            await using var command=connection.CreateCommand();
            command.CommandText="SELECT document, storage_encoding, cache_revision FROM asset_generation_metadata WHERE asset_id=$id";
            command.Parameters.AddWithValue("$id",asset.Id);
            await using var reader=await command.ExecuteReaderAsync();
            Require(await reader.ReadAsync(),"row exists");
            return (reader.GetFieldValue<byte[]>(0),reader.GetInt64(1),reader.GetInt64(2));
        }
        var original=await ReadRow();
        Require(original.Encoding==0&&original.Revision==1,"explicit diagnostic raw");

        // Recreate exact v11 schema shape with a real retained raw row. Migration
        // must not rewrite payload, revision, or the preexisting library.
        await using(var connection=await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command=connection.CreateCommand();
            command.CommandText="DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DROP TABLE asset_similarity_background_signature; DROP TABLE asset_similarity_signature; DROP TABLE saved_search_catalog_identity; DROP TABLE saved_search_override; DROP TABLE saved_search; DROP TABLE generation_search_value; DROP TABLE generation_search_stage; DROP TABLE generation_search_term; DROP TABLE generation_search_document; ALTER TABLE asset_generation_metadata DROP COLUMN storage_encoding; DELETE FROM schema_migrations WHERE version>=12;";
            await command.ExecuteNonQueryAsync();
            command.CommandText="SELECT max(version) FROM schema_migrations;";
            Require(Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)==11,"exact v11 migration history");
            command.CommandText="SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='asset_similarity_signature';";
            Require(Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture)==0,"v11 contains no v16 derived table");
        }
        LibraryDatabase.ClearPools();
        db=new LibraryDatabase(dbPath);
        await db.InitializeAsync();
        rawRepo=new LibraryRepository(db,false);
        var migrated=await ReadRow();
        Require(migrated.Encoding==0&&migrated.Revision==1&&migrated.Bytes.AsSpan().SequenceEqual(original.Bytes),"v11 row preserved byte for byte");
        Require((await rawRepo.GetLibraryAsync(library.Id))?.Name=="Storage 823","v11 library preserved");
        Require((await rawRepo.GetGenerationMetadataAsync(stamp))?.RawText.Single().Text==positive,"legacy raw read");

        var candidate=new LibraryRepository(db);
        Require(await candidate.RefreshGenerationMetadataAsync(doc,1),"compressed refresh");
        var packed=await ReadRow();
        Require(packed.Encoding==1&&packed.Revision==2&&packed.Bytes.Length<original.Bytes.Length,"compressed frame and CAS revision");
        Require(!await candidate.RefreshGenerationMetadataAsync(doc,1),"stale refresh refused");
        var read=await rawRepo.GetGenerationMetadataEntryAsync(stamp);
        Require(read?.CacheRevision==2&&read.Document.RawText.Single().Text==positive&&
            read.Document.Stages.Single().SeedDecimal=="18446744073709551615","dual read by raw diagnostic repository");

        async Task ReplaceBytes(byte[] bytes)
        {
            await using var connection=await db.OpenConnectionAsync(CancellationToken.None);
            await using var command=connection.CreateCommand();
            command.CommandText="UPDATE asset_generation_metadata SET document=$blob WHERE asset_id=$id";
            command.Parameters.Add("$blob",SqliteType.Blob).Value=bytes;
            command.Parameters.AddWithValue("$id",asset.Id);
            Require(await command.ExecuteNonQueryAsync()==1,"fixture mutation");
        }
        var broken=(byte[])packed.Bytes.Clone();broken[8]^=1;
        await ReplaceBytes(broken);
        try { _=await rawRepo.GetGenerationMetadataEntryAsync(stamp);throw new InvalidOperationException("corrupt compressed row accepted"); }
        catch(InvalidDataException){}
        await ReplaceBytes(packed.Bytes);
        Require(GenerationMetadataStorageCodec.Decode(packed.Bytes).AsSpan().SequenceEqual(original.Bytes),
            "stored frame decodes to exact original serialized document");
        async Task Execute(string sql)
        {
            await using var connection=await db.OpenConnectionAsync(CancellationToken.None);
            await using var command=connection.CreateCommand();
            command.CommandText=sql;
            await command.ExecuteNonQueryAsync();
        }
        // Inject an abort after the guarded UPDATE has selected the compressed row.
        await Execute("CREATE TRIGGER reject_storage_823 BEFORE UPDATE ON asset_generation_metadata BEGIN SELECT RAISE(ABORT, 'storage fault'); END;");
        try
        {
            await candidate.RefreshGenerationMetadataAsync(doc with {Issues=["fault"]},2);
            throw new InvalidOperationException("compressed SQL failure lost");
        }
        catch(SqliteException){}
        finally { await Execute("DROP TRIGGER reject_storage_823;"); }
        var rolledBack=await ReadRow();
        Require(rolledBack.Encoding==1&&rolledBack.Revision==2&&rolledBack.Bytes.AsSpan().SequenceEqual(packed.Bytes),
            "rollback preserves frame, encoding and cache revision");
        using(var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            try
            {
                await candidate.RefreshGenerationMetadataAsync(doc,2,cancel.Token);
                throw new InvalidOperationException("compressed cancellation lost");
            }
            catch(OperationCanceledException){}
        }
        var cancelled=await ReadRow();
        Require(cancelled.Encoding==1&&cancelled.Revision==2&&cancelled.Bytes.AsSpan().SequenceEqual(packed.Bytes),
            "cancellation preserves compressed row");

        // Explicit raw diagnostic writer can refresh a compressed row back to raw atomically.
        Require(await rawRepo.RefreshGenerationMetadataAsync(doc,2),"raw refresh after compressed");
        var restored=await ReadRow();
        Require(restored.Encoding==0&&restored.Revision==3&&restored.Bytes.AsSpan().SequenceEqual(original.Bytes),"raw restoration");
        var missing=doc with {Family=MetadataFamily.Unknown,Status=MetadataStatus.Missing,RawText=[],Stages=[]};
        Require(await candidate.RefreshGenerationMetadataAsync(missing,3),"small negative refresh");
        var negative=await ReadRow();
        Require(negative.Encoding==0&&negative.Revision==4,"negative bypass");
        Require((await candidate.GetGenerationMetadataAsync(stamp))?.Status==MetadataStatus.Missing,"negative roundtrip");
        Require(await candidate.RefreshGenerationMetadataAsync(doc,4),"compressed refresh again");
        LibraryDatabase.ClearPools();
        db=new LibraryDatabase(dbPath);
        await db.InitializeAsync();
        rawRepo=new LibraryRepository(db,false);
        var restart=await rawRepo.GetGenerationMetadataEntryAsync(stamp);
        Require(restart?.CacheRevision==5&&restart.Document.RawText.Single().Text==positive,"compressed restart");
        candidate=new LibraryRepository(db);
        var race=await Task.WhenAll(
            Task.Run(()=>candidate.RefreshGenerationMetadataAsync(doc with {Issues=["packed winner"]},5)),
            Task.Run(()=>rawRepo.RefreshGenerationMetadataAsync(doc with {Issues=["raw winner"]},5)));
        Require(race.Count(x=>x)==1,"one mixed-encoding CAS winner");
        var winner=await ReadRow();
        var winnerDoc=await rawRepo.GetGenerationMetadataEntryAsync(stamp);
        Require(winner.Revision==6&&winner.Encoding==(race[0]?1:0)&&
            winnerDoc?.CacheRevision==6&&winnerDoc.Document.Issues.Single()==(race[0]?"packed winner":"raw winner"),"atomic winning payload/encoding");
        Require(await candidate.RefreshGenerationMetadataAsync(doc,6),"restore compressed before source change");
        await rawRepo.UpsertAssetsAsync(library.Id,[new AssetUpsert(relative,129,modified.AddSeconds(1))]);
        Require(await rawRepo.GetGenerationMetadataAsync(stamp) is null&&
            !await candidate.RefreshGenerationMetadataAsync(doc,7)&&!await candidate.StoreGenerationMetadataAsync(doc),"stale source rejected");
        var stale=await ReadRow();
        Require(stale.Encoding==1&&stale.Revision==7,"stale request did not alter retained row");
        Require(await rawRepo.RemoveAssetAsync(library.Id,relative),"delete");
        Require(await rawRepo.GetGenerationMetadataAsync(stamp) is null&&!await candidate.RefreshGenerationMetadataAsync(doc,7),"deleted compressed row rejected");
        Console.WriteLine($"[metadata-823-integration] v11 migration, exact serialized bytes, mixed CAS, rollback, cancellation, checksum rejection, negative bypass, restart, source change and deletion passed raw={original.Bytes.Length} framed={packed.Bytes.Length}");
    }
}
