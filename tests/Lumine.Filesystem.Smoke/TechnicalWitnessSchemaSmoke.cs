using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class TechnicalWitnessSchemaSmoke
{
    internal static async Task RunAsync(string root)
    {
        var libraryRoot=Path.Combine(root,"library");
        Directory.CreateDirectory(libraryRoot);
        var databasePath=Path.Combine(root,"catalog.db");
        var legacyPath=Path.Combine(libraryRoot,"legacy.jpg");
        await File.WriteAllBytesAsync(legacyPath,[1,2,3,4]);
        var database=new LibraryDatabase(databasePath);
        await database.InitializeAsync();
        var repo=new LibraryRepository(database);
        var library=await repo.RegisterLibraryAsync("Witness schema",libraryRoot);
        var reconciler=new LibraryReconciler(repo);
        Require((await reconciler.ReconcileAsync(library.Id)).Completed,"Legacy seed reconcile failed.");
        var legacy=await repo.GetAssetAsync(library.Id,"legacy.jpg")??throw new InvalidOperationException("Legacy seed absent.");
        var legacyIdentity=FileSourceIdentityProbe.Read(legacyPath);
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id,legacy.Id,legacy.SourceRevision,legacy.FileSize,
            legacy.ModifiedAtUtc.UtcDateTime.Ticks,new AssetTechnicalMetadata(1,1,1,1,false,"jpeg",legacyIdentity.Value)),
            "Legacy metadata write failed.");
        _=await repo.SetUserMetadataAsync(library.Id,legacy.Id,new AssetUserMetadataUpdate(Favorite:true,Rating:5,Notes:"preserve",Tags:["witness-legacy"]));

        // Migration 18 is one additive column. Reconstruct the schema-17
        // database by removing only that new column and its migration row,
        // leaving preexisting real catalog/user rows intact.
        SqliteConnection.ClearAllPools();
        await using(var connection=new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command=connection.CreateCommand();
            command.CommandText="DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DELETE FROM schema_migrations WHERE version=18;";
            await command.ExecuteNonQueryAsync();
        }
        SqliteConnection.ClearAllPools();
        await database.InitializeAsync();
        repo=new LibraryRepository(database);
        reconciler=new LibraryReconciler(repo);
        var migrated=await repo.GetAssetAsync(library.Id,"legacy.jpg")??throw new InvalidOperationException("Migration deleted legacy.");
        var user=await repo.GetUserMetadataAsync(library.Id,legacy.Id);
        Require(migrated.Id==legacy.Id && migrated.SourceRevision==legacy.SourceRevision
            && migrated.SourceIdentity==legacyIdentity.Value && migrated.VerifiedContentIdentity is null
            && user is { Favorite:true, Rating:5, Notes:"preserve" } && user.Tags.Contains("witness-legacy"),
            "Migration changed legacy technical/user evidence.");
        Console.WriteLine("[witness-schema] PASS simulated exact additive v17 schema upgrade preserving legacy metadata and user labels.");

        var path=Path.Combine(libraryRoot,"same-stat.bmp");
        const int side=2640;
        const int pixelOffset=54+(side/2*side+side/2)*3;
        var bytes=new byte[54+side*side*3];
        new Random(1701).NextBytes(bytes.AsSpan(54));
        bytes[0]=(byte)'B';bytes[1]=(byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2,4),bytes.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10,4),54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14,4),40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18,4),side);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22,4),side);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(26,2),1);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(28,2),24);
        bytes[pixelOffset]=17;
        var digestA="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        bytes[pixelOffset]=213;
        var digestB="sha256:"+Convert.ToHexStringLower(SHA256.HashData(bytes));
        await File.WriteAllBytesAsync(path,bytes);
        var stamp=DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(path,stamp);
        Require((await reconciler.ReconcileAsync(library.Id)).Completed,"Sparse source seed failed.");
        var seed=await repo.GetAssetAsync(library.Id,"same-stat.bmp")??throw new InvalidOperationException("Sparse seed absent.");
        FileSourceIdentity? oldStamp=null;
        for(var trial=0;trial<256;trial++)
        {
            Patch(path,pixelOffset,17,stamp);
            var before=FileSourceIdentityProbe.Read(path);
            Patch(path,pixelOffset,213,stamp);
            var after=FileSourceIdentityProbe.Read(path);
            if(before.Kind==FileSourceIdentityKind.WindowsFileId && before.Value==after.Value)
            { oldStamp=before;break; }
        }
        Require(oldStamp is not null,"No actual Windows weak-token collision on sparse 20MB mutation.");
        using(var stream=File.OpenRead(path))
            Require(FileSourceIdentityProbe.ReadContentHash(stream).Value==digestB,"Sparse mutation content did not match expected.");
        var metadata=new AssetTechnicalMetadata(side,side,side,side,false,"bmp",oldStamp!.Value)
            { VerifiedContentIdentity=digestA };
        // Persist the A witness after the colliding B overwrite to model the
        // identical offline catalog state without a database delay in the
        // critical mutation window.
        Require(await repo.UpdateTechnicalMetadataAsync(library.Id,seed.Id,seed.SourceRevision,
            seed.FileSize,seed.ModifiedAtUtc.UtcDateTime.Ticks,metadata),"Witness persistence failed.");
        Require(!await repo.UpdateTechnicalMetadataAsync(library.Id,seed.Id,seed.SourceRevision,
            seed.FileSize,seed.ModifiedAtUtc.UtcDateTime.Ticks,metadata with { VerifiedContentIdentity=digestB }),
            "Conflicting content witness silently replaced an established witness.");
        var batch=await repo.UpdateTechnicalMetadataBatchAsync(library.Id,
            [new TechnicalMetadataBatchItem(seed.Id,seed.SourceRevision,seed.FileSize,seed.ModifiedAtUtc.UtcDateTime.Ticks,
                metadata with { VerifiedContentIdentity=null })]);
        Require(batch.Count==1 && batch[0],"Compatible metadata-only update failed.");
        var current=await repo.GetAssetAsync(library.Id,"same-stat.bmp");
        var byIds=await repo.GetAssetsByIdsAsync(library.Id,[seed.Id]);
        var page=await repo.GetAssetPageAsync(library.Id,100);
        Require(current?.VerifiedContentIdentity==digestA && byIds.Single().VerifiedContentIdentity==digestA
            && page.Items.Single(x=>x.Id==seed.Id).VerifiedContentIdentity==digestA,
            "Guarded digest was lost or a projection omitted it.");
        var tracked=await repo.LoadTrackedSourceIdentitiesAsync(library.Id,[LibraryPaths.RelativePathKey("same-stat.bmp")]);
        Require(tracked.Values.Single().VerifiedContentIdentity==digestA,"Tracked reconciliation projection lost the witness.");
        Console.WriteLine("[witness-schema] PASS single/batch CAS, legacy-null preservation, asset and tracked projections.");
        Require((await reconciler.ReconcileAsync(library.Id)).Completed,"Verified offline reconcile failed.");
        var changed=await repo.GetAssetAsync(library.Id,"same-stat.bmp");
        Require(changed is not null && changed.SourceRevision==seed.SourceRevision+1
            && changed.SourceIdentity is null && changed.VerifiedContentIdentity is null,
            "Verified offline sparse mutation did not invalidate old revision.");
        var legacyAfter=await repo.GetAssetAsync(library.Id,"legacy.jpg");
        Require(legacyAfter?.SourceRevision==legacy.SourceRevision,"Unchanged legacy weak identity spuriously revised.");
        Console.WriteLine("[witness-schema] PASS real 20MB sparse same-stat weak collision advances revision; legacy unchanged.");
    }
    private static void Patch(string path,int offset,byte value,DateTime stamp)
    {
        using(var stream=new FileStream(path,FileMode.Open,FileAccess.Write,FileShare.None))
        { stream.Position=offset;stream.WriteByte(value); }
        File.SetLastWriteTimeUtc(path,stamp);
    }
    private static void Require(bool ok,string message)
    { if(!ok)throw new InvalidOperationException(message); }
}
