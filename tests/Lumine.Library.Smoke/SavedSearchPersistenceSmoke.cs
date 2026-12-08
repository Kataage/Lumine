using System.Globalization;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class SavedSearchPersistenceSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Saved search #835 persistence: " + detail);
    }

    private static async Task Execute(LibraryDatabase db, string sql)
    {
        await using var c = await db.OpenConnectionAsync(CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> Scalar(LibraryDatabase db, string sql)
    {
        await using var c = await db.OpenConnectionAsync(CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture) ?? "";
    }

    internal static async Task RunAsync(string parent)
    {
        var root = Path.Combine(parent, "smart-persistence-835");
        var firstRoot = Path.Combine(root, "first");
        var secondRoot = Path.Combine(root, "second");
        Directory.CreateDirectory(firstRoot); Directory.CreateDirectory(secondRoot);
        var db = new LibraryDatabase(Path.Combine(root, "catalog.db"));
        await db.InitializeAsync();
        var repo = new LibraryRepository(db);
        var library = await repo.RegisterLibraryAsync("first", firstRoot);
        var foreign = await repo.RegisterLibraryAsync("second", secondRoot);
        await repo.UpsertAssetsAsync(library.Id, [new AssetUpsert("a.png", 123, DateTimeOffset.UtcNow)]);
        var asset = await repo.GetAssetAsync(library.Id, "a.png") ?? throw new InvalidOperationException();
        await repo.SetUserMetadataAsync(library.Id, asset.Id, new(Rating:4, Favorite:true, Notes:"keep", Tags:["共通"]));
        // Recreate actual v13 shape and inject late DDL conflict. Existing
        // source/user data and migration history must be unchanged on failure.
        await Execute(db, """
            DROP TABLE saved_search_override;
            DROP TABLE saved_search;
            DELETE FROM schema_migrations WHERE version=14;
            CREATE TABLE saved_search_override(conflict INTEGER);
            """);
        try { await db.InitializeAsync(); throw new InvalidOperationException("expected migration failure"); }
        catch (SqliteException) { }
        Require(await Scalar(db, "SELECT max(version) FROM schema_migrations") == "13", "rollback history");
        Require(await Scalar(db, "SELECT count(*) FROM sqlite_master WHERE name='saved_search'") == "0", "rollback DDL");
        await Execute(db, "DROP TABLE saved_search_override;");
        await db.InitializeAsync(); await db.InitializeAsync();
        Require(await Scalar(db, "SELECT max(version) FROM schema_migrations") == "14", "v14 migration");
        Require(await Scalar(db, "SELECT count(*) FROM saved_search") == "0" &&
            await Scalar(db, "SELECT count(*) FROM saved_search_override") == "0", "no backfill");
        Require(await repo.GetUserMetadataAsync(library.Id, asset.Id) is {Rating:4, Favorite:true, Notes:"keep"}, "user data preserved");

        var query = new AssetQuery("日本語", ["共通"], MinRating:4, Favorite:true,
            SortOrder:AssetSortOrder.FileNameAscending)
        {
            Generation = new GenerationSearchQuery([[new(GenerationSearchField.Seed, "18446744073709551615")]],
                SameStage:false, Family:MetadataFamily.ComfyGraph)
        };
        var created = await repo.CreateSavedSearchAsync(library.Id, "  制作 A  ", query);
        Require(created.Status == SavedSearchWriteStatus.Applied && created.Revision == 1, "create");
        long id = created.Id!.Value;
        Require((await repo.CreateSavedSearchAsync(library.Id, "制作 Ａ", query)).Status == SavedSearchWriteStatus.NameConflict,
            "normalized name uniqueness");
        var other = await repo.CreateSavedSearchAsync(foreign.Id, "制作 A", new AssetQuery());
        Require(other.Status == SavedSearchWriteStatus.Applied, "library-scoped name");
        Require(await repo.GetSavedSearchAsync(foreign.Id, id) is null, "foreign read isolation");
        Require((await repo.UpdateSavedSearchAsync(foreign.Id,id,1,"other",query)).Status == SavedSearchWriteStatus.Conflict,
            "foreign edit isolation");
        var summary = (await repo.ListSavedSearchesAsync(library.Id)).Single();
        Require(summary.Id == id && summary.Name == "制作 A" && summary.Revision == 1, "summary");
        var restored = await repo.GetSavedSearchAsync(library.Id, id) ?? throw new InvalidOperationException();
        Require(SavedSearchCodec.Encode(restored.Query).SequenceEqual(SavedSearchCodec.Encode(query)), "payload exact");
        var next = query with { SearchText = "changed" };
        var edit = await repo.UpdateSavedSearchAsync(library.Id, id, 1, "作品", next);
        Require(edit.Status == SavedSearchWriteStatus.Applied && edit.Revision == 2, "edit");
        Require((await repo.UpdateSavedSearchAsync(library.Id,id,1,"stale",query)).Status == SavedSearchWriteStatus.Conflict,
            "stale edit rejected");
        Require((await repo.DeleteSavedSearchAsync(library.Id,id,1)).Status == SavedSearchWriteStatus.Conflict,
            "stale delete rejected");

        // A corrupt/unknown payload is still listed and never treated as
        // an unrestricted query. Restore fixture bytes via guarded edit.
        await Execute(db, $"UPDATE saved_search SET query_payload=X'63000000' WHERE id={id.ToString(CultureInfo.InvariantCulture)};");
        Require((await repo.ListSavedSearchesAsync(library.Id)).Single().Id == id, "summary independent of payload");
        try { _ = await repo.GetSavedSearchAsync(library.Id,id); throw new InvalidOperationException("expected invalid payload"); }
        catch (InvalidDataException) { }
        Require((await repo.UpdateSavedSearchAsync(library.Id,id,2,"作品",next)).Revision == 3, "explicit repair");
        LibraryDatabase.ClearPools();
        db = new LibraryDatabase(db.DatabasePath); await db.InitializeAsync(); repo = new LibraryRepository(db);
        restored = await repo.GetSavedSearchAsync(library.Id,id) ?? throw new InvalidOperationException();
        Require(restored.Summary.Revision == 3 && restored.Query.SearchText == "changed", "reopen");

        var deleted = await repo.DeleteSavedSearchAsync(library.Id,id,3);
        Require(deleted.Status == SavedSearchWriteStatus.Applied && deleted.Revision == 4 &&
            await repo.GetSavedSearchAsync(library.Id,id) is null &&
            (await repo.ListSavedSearchesAsync(library.Id)).Count == 0, "delete hides definition");
        Require((await repo.UndoDeleteSavedSearchAsync(foreign.Id,id,4)).Status == SavedSearchWriteStatus.Conflict,
            "foreign undo");
        var tombstone = await repo.GetDeletedSavedSearchAsync(library.Id);
        Require(tombstone?.Id == id && tombstone.Revision == 4 &&
            await repo.GetDeletedSavedSearchAsync(foreign.Id) is null, "scoped deletion summary");
        var collision = await repo.CreateSavedSearchAsync(library.Id,"作品",query);
        Require((await repo.UndoDeleteSavedSearchAsync(library.Id,id,4)).Status == SavedSearchWriteStatus.NameConflict,
            "undo collision does not overwrite");
        Require((await repo.RenameSavedSearchAsync(library.Id,collision.Id!.Value,1,"別作品")).Status == SavedSearchWriteStatus.Applied,
            "rename collision");
        Require((await repo.RenameSavedSearchAsync(library.Id,collision.Id.Value,1,"stale")).Status == SavedSearchWriteStatus.Conflict,
            "stale rename");
        Require(SavedSearchCodec.Encode((await repo.GetSavedSearchAsync(library.Id,collision.Id.Value))!.Query)
            .SequenceEqual(SavedSearchCodec.Encode(query)), "rename preserves exact payload");
        LibraryDatabase.ClearPools();
        repo = new LibraryRepository(new LibraryDatabase(db.DatabasePath));
        Require((await repo.UndoDeleteSavedSearchAsync(library.Id,id,4)).Revision == 5, "undo survives reopen");
        Require((await repo.UndoDeleteSavedSearchAsync(library.Id,id,4)).Status == SavedSearchWriteStatus.Conflict,
            "undo cannot repeat");
        Require((await repo.DeleteSavedSearchAsync(library.Id,id,5)).Revision == 6, "delete again");
        // Inject failure after prior tombstone purge. Transaction must
        // preserve the prior Undo and leave second definition active.
        await Execute(db, "CREATE TRIGGER reject_delete BEFORE UPDATE OF deleted ON saved_search WHEN NEW.deleted=1 BEGIN SELECT RAISE(ABORT,'test delete rollback'); END;");
        try { await repo.DeleteSavedSearchAsync(library.Id,collision.Id.Value,2); throw new InvalidOperationException("expected delete rollback"); }
        catch (SqliteException) { }
        await Execute(db, "DROP TRIGGER reject_delete;");
        Require(await repo.GetSavedSearchAsync(library.Id,collision.Id.Value) is not null &&
            await Scalar(db, "SELECT count(*) FROM saved_search WHERE deleted=1") == "1", "delete rollback");
        Require((await repo.DeleteSavedSearchAsync(library.Id,collision.Id.Value,2)).Revision == 3, "second delete");
        Require((await repo.UndoDeleteSavedSearchAsync(library.Id,id,6)).Status == SavedSearchWriteStatus.Conflict,
            "bounded prior tombstone purged");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await repo.CreateSavedSearchAsync(library.Id,"cancelled",query,cancelled.Token); throw new InvalidOperationException("expected cancellation"); }
        catch (OperationCanceledException) { }
        Require((await repo.ListSavedSearchesAsync(library.Id)).Count == 0, "cancel leaves no insert");
        Require(await repo.RemoveLibraryRegistrationAsync(library.Id), "library unregister");
        Require((await repo.ListSavedSearchesAsync(library.Id)).Count == 0 &&
            (await repo.ListSavedSearchesAsync(foreign.Id)).Single().Id == other.Id &&
            await Scalar(db,"SELECT count(*) FROM saved_search") == "1", "library cascade isolation");
        Require(await Scalar(db,"SELECT count(*) FROM pragma_foreign_key_check") == "0", "foreign key check");
        Console.WriteLine("[smart-835-persistence] v13-v14 rollback/reopen, immutable CRUD, conflicts, corruption, bounded delete Undo, cancellation and scoped cascade passed");
    }
}
