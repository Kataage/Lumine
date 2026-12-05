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
        var rawRepo=new LibraryRepository(db);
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
        Require(original.Encoding==0&&original.Revision==1,"default raw");

        // Recreate exact v11 schema shape with a real retained raw row. Migration
        // must not rewrite payload, revision, or the preexisting library.
        await using(var connection=await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var command=connection.CreateCommand();
            command.CommandText="ALTER TABLE asset_generation_metadata DROP COLUMN storage_encoding; DELETE FROM schema_migrations WHERE version=12;";
            await command.ExecuteNonQueryAsync();
        }
        LibraryDatabase.ClearPools();
        db=new LibraryDatabase(dbPath);
        await db.InitializeAsync();
        rawRepo=new LibraryRepository(db);
        var migrated=await ReadRow();
        Require(migrated.Encoding==0&&migrated.Revision==1&&migrated.Bytes.AsSpan().SequenceEqual(original.Bytes),"v11 row preserved byte for byte");
        Require((await rawRepo.GetLibraryAsync(library.Id))?.Name=="Storage 823","v11 library preserved");
        Require((await rawRepo.GetGenerationMetadataAsync(stamp))?.RawText.Single().Text==positive,"legacy raw read");

        var candidate=new LibraryRepository(db,true);
        Require(await candidate.RefreshGenerationMetadataAsync(doc,1),"compressed refresh");
        var packed=await ReadRow();
        Require(packed.Encoding==1&&packed.Revision==2&&packed.Bytes.Length<original.Bytes.Length,"compressed frame and CAS revision");
        Require(!await candidate.RefreshGenerationMetadataAsync(doc,1),"stale refresh refused");
        var read=await rawRepo.GetGenerationMetadataEntryAsync(stamp);
        Require(read?.CacheRevision==2&&read.Document.RawText.Single().Text==positive&&
            read.Document.Stages.Single().SeedDecimal=="18446744073709551615","dual read by default repository");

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

        // Default writer can refresh a compressed row back to raw atomically.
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
        rawRepo=new LibraryRepository(db);
        var restart=await rawRepo.GetGenerationMetadataEntryAsync(stamp);
        Require(restart?.CacheRevision==5&&restart.Document.RawText.Single().Text==positive,"compressed restart");
        Require(await rawRepo.RemoveAssetAsync(library.Id,relative),"delete");
        Require(await rawRepo.GetGenerationMetadataAsync(stamp) is null&&!await candidate.RefreshGenerationMetadataAsync(doc,5),"deleted compressed row rejected");
        Console.WriteLine($"[metadata-823-integration] v11 migration, raw/compressed CAS, checksum rejection, negative bypass, restart and deletion passed raw={original.Bytes.Length} framed={packed.Bytes.Length}");
    }
}
