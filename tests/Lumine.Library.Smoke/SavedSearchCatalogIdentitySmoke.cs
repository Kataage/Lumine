using System.Globalization;
using Lumine.Library;

internal static class SavedSearchCatalogIdentitySmoke
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException("Saved search #835 catalog identity: "+detail);
    }

    private static async Task<string> Scalar(LibraryDatabase db,string sql)
    {
        await using var connection=await db.OpenConnectionAsync(CancellationToken.None);
        await using var command=connection.CreateCommand();
        command.CommandText=sql;
        return Convert.ToString(await command.ExecuteScalarAsync(),CultureInfo.InvariantCulture)??"";
    }

    internal static async Task RunAsync(string parent)
    {
        string root=Path.Combine(parent,"catalog-identity");
        Directory.CreateDirectory(root);
        string first=Path.Combine(root,"first.db"), second=Path.Combine(root,"second.db");
        var db=new LibraryDatabase(first);
        await db.InitializeAsync();
        // Recreate a genuine v14 catalog with existing saved data.
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("first",root);
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("a.png",10,DateTimeOffset.UtcNow)]);
        var asset=(await repo.GetAssetAsync(library.Id,"a.png"))!;
        long id=(await repo.CreateSavedSearchAsync(library.Id,"old",new AssetQuery())).Id!.Value;
        await using(var c=await db.OpenConnectionAsync(CancellationToken.None))
        {
            await using var cmd=c.CreateCommand();
            cmd.CommandText="DROP TABLE library_content_verification; ALTER TABLE asset_technical_metadata DROP COLUMN verified_content_identity; DROP TABLE asset_similarity_background_signature; DROP TABLE asset_similarity_signature; DROP TABLE saved_search_catalog_identity; DELETE FROM schema_migrations WHERE version>=15;";
            await cmd.ExecuteNonQueryAsync();
        }
        Require(await Scalar(db,"SELECT max(version) FROM schema_migrations")=="14","exact v14 migration history");
        Require(await Scalar(db,"SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='asset_similarity_signature'")=="0",
            "v14 contains no v16 derived table");
        await db.InitializeAsync();
        Require(await Scalar(db,"SELECT max(version) FROM schema_migrations")==
            LibraryDatabase.SupportedSchemaVersion.ToString(CultureInfo.InvariantCulture),"complete migration history");
        string key=await Scalar(db,"SELECT identity FROM saved_search_catalog_identity");
        Require(key.Length==32 && (await repo.GetSavedSearchAsync(library.Id,id))?.Summary.Name=="old","v14 upgrade preserves definition");
        await db.InitializeAsync();
        Require(key==await Scalar(db,"SELECT identity FROM saved_search_catalog_identity"),"identity stable on initialization");
        var changed=await repo.RenameSavedSearchAsync(library.Id,id,1,"renamed");
        var definitionReceipt=changed.Undo!;
        var manual=await repo.SetSavedSearchOverridesAsync(library.Id,id,2,
            [new(asset.Id,asset.SourceRevision,SavedSearchDisposition.Include)]);
        var overrideReceipt=manual.Undo!;
        // Separate definition receipt with matching revision for replacement.
        long definitionId=(await repo.CreateSavedSearchAsync(library.Id,"definition",new AssetQuery())).Id!.Value;
        var definitionChange=await repo.RenameSavedSearchAsync(library.Id,definitionId,1,"definition changed");
        var scope=(await repo.OpenSavedSearchScopeAsync(library.Id,id))!;
        var scoped=new AssetQuery{SavedSearch=scope};
        Require(await repo.CountAssetsAsync(library.Id,scoped)==1,"original scope");

        var otherDb=new LibraryDatabase(second);
        await otherDb.InitializeAsync();
        var otherRepo=new LibraryRepository(otherDb);
        var otherLibrary=await otherRepo.RegisterLibraryAsync("second",root);
        await otherRepo.UpsertAssetsAsync(otherLibrary.Id,[new AssetUpsert("a.png",10,DateTimeOffset.UtcNow)]);
        var otherAsset=(await otherRepo.GetAssetAsync(otherLibrary.Id,"a.png"))!;
        long otherId=(await otherRepo.CreateSavedSearchAsync(otherLibrary.Id,"old",new AssetQuery())).Id!.Value;
        await otherRepo.RenameSavedSearchAsync(otherLibrary.Id,otherId,1,"renamed");
        await otherRepo.SetSavedSearchOverridesAsync(otherLibrary.Id,otherId,2,
            [new(otherAsset.Id,otherAsset.SourceRevision,SavedSearchDisposition.Include)]);
        long otherDefinitionId=(await otherRepo.CreateSavedSearchAsync(otherLibrary.Id,"definition",new AssetQuery())).Id!.Value;
        await otherRepo.RenameSavedSearchAsync(otherLibrary.Id,otherDefinitionId,1,"definition changed");
        Require(otherLibrary.Id==library.Id&&otherId==id&&otherAsset.Id==asset.Id&&
            otherDefinitionId==definitionId&&otherAsset.SourceRevision==asset.SourceRevision,"matching integer identity fixture");
        Require(key!=await Scalar(otherDb,"SELECT identity FROM saved_search_catalog_identity"),"independent random identity");

        async Task Reject(LibraryRepository target)
        {
            Require(await target.CountAssetsAsync(library.Id,scoped)==0,"foreign count");
            Require((await target.GetOrderedAssetIdsAsync(library.Id,scoped)).Count==0,"foreign ordered ids");
            Require((await target.GetAssetPageAsync(library.Id,scoped,64)).Items.Count==0,"foreign page");
            Require((await target.GetAssetIndicesAsync(library.Id,scoped,[asset.Id])).Count==0,"foreign rank");
            Require(!await target.IsSavedSearchScopeCurrentAsync(library.Id,scope),"foreign diagnostic");
            Require((await target.UndoSavedSearchOverridesAsync(overrideReceipt)).Status==SavedSearchWriteStatus.Conflict,"foreign override receipt");
            Require((await target.UndoSavedSearchDefinitionAsync(definitionChange.Undo!)).Status==SavedSearchWriteStatus.Conflict,"foreign definition receipt");
        }
        await Reject(otherRepo);

        // Close pooled connections, checkpoint both catalogs, then replace
        // the path using an independently initialized catalog with matching
        // folder/asset IDs and revisions. No stale scope or receipt applies.
        await db.CheckpointAsync();await otherDb.CheckpointAsync();
        LibraryDatabase.ClearPools();
        foreach(string suffix in new[]{"-wal","-shm"})
        {
            Require(!File.Exists(first+suffix)&&!File.Exists(second+suffix),"closed SQLite sidecars");
        }
        File.Move(second,first,overwrite:true);
        var replacement=new LibraryRepository(new LibraryDatabase(first));
        await Reject(replacement);
        Require((await replacement.GetSavedSearchAsync(library.Id,definitionId))?.Summary.Name=="definition changed","replacement not modified");
        var fresh=(await replacement.OpenSavedSearchScopeAsync(library.Id,id))!;
        Require(await replacement.CountAssetsAsync(library.Id,new AssetQuery{SavedSearch=fresh})==1,"fresh replacement scope");
        Console.WriteLine("[smart-835-catalog-identity] v14 upgrade, stable identity, equal IDs/revisions, foreign and same-path replacement count/page/order/rank/undo passed");
    }
}
