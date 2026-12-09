using System.Globalization;
using Lumine.Library;
using Microsoft.Data.Sqlite;

internal static class SavedSearchOverrideSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Saved search #835 overrides: " + detail);
    }

    private static async Task Execute(LibraryDatabase db, string sql)
    {
        await using var c = await db.OpenConnectionAsync(CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<long> Count(LibraryDatabase db)
    {
        await using var c = await db.OpenConnectionAsync(CancellationToken.None);
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM saved_search_override;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    internal static async Task RunAsync(string parent)
    {
        string root = Path.Combine(parent, "smart-overrides-835");
        string first = Path.Combine(root,"first"), second = Path.Combine(root,"second");
        Directory.CreateDirectory(first); Directory.CreateDirectory(second);
        var db = new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await db.InitializeAsync();
        var repo = new LibraryRepository(db);
        var lib = await repo.RegisterLibraryAsync("first",first);
        var foreign = await repo.RegisterLibraryAsync("second",second);
        var now = DateTimeOffset.UtcNow;
        await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert("a.png",10,now),new AssetUpsert("b.png",20,now)]);
        await repo.UpsertAssetsAsync(foreign.Id,[new AssetUpsert("c.png",30,now)]);
        var a = (await repo.GetAssetAsync(lib.Id,"a.png"))!;
        var b = (await repo.GetAssetAsync(lib.Id,"b.png"))!;
        var c = (await repo.GetAssetAsync(foreign.Id,"c.png"))!;
        long id = (await repo.CreateSavedSearchAsync(lib.Id,"例外",new AssetQuery("match"))).Id!.Value;
        SavedSearchOverrideChange A(SavedSearchDisposition disposition) => new(a.Id,a.SourceRevision,disposition);
        SavedSearchOverrideChange B(SavedSearchDisposition disposition) => new(b.Id,b.SourceRevision,disposition);

        var applied = await repo.SetSavedSearchOverridesAsync(lib.Id,id,1,
            [A(SavedSearchDisposition.Include),B(SavedSearchDisposition.Exclude)]);
        Require(applied.Status == SavedSearchWriteStatus.Applied && applied.Revision == 2 &&
            applied.Undo is not null && await Count(db) == 2, "atomic mixed batch");
        var states = (await repo.GetSavedSearchOverrideStatesAsync(lib.Id,id,2,[a.Id,b.Id,c.Id]))!;
        Require(states.Count == 2 && states[0].Disposition == SavedSearchDisposition.Include &&
            states[1].Disposition == SavedSearchDisposition.Exclude, "scoped current states");
        Require(await repo.GetSavedSearchOverrideStatesAsync(foreign.Id,id,2,[c.Id]) is null, "foreign definition");
        Require((await repo.SetSavedSearchOverridesAsync(lib.Id,id,2,[A(SavedSearchDisposition.Include)])).Status ==
            SavedSearchWriteStatus.Unchanged, "no-op does not advance revision");
        Require((await repo.SetSavedSearchOverridesAsync(lib.Id,id,1,[A(SavedSearchDisposition.Automatic)])).Status ==
            SavedSearchWriteStatus.Conflict, "stale folder");
        Require((await repo.SetSavedSearchOverridesAsync(lib.Id,id,2,[A(SavedSearchDisposition.Automatic),
            new(c.Id,c.SourceRevision,SavedSearchDisposition.Include)])).Status ==
            SavedSearchWriteStatus.AssetConflict && await Count(db) == 2, "foreign batch rejected atomically");

        // Inject a fault after the first row is changed. Both exception rows
        // and the revision must roll back, not just the second statement.
        await Execute(db,$"CREATE TRIGGER reject_override BEFORE UPDATE ON saved_search_override WHEN NEW.asset_id={b.Id.ToString(CultureInfo.InvariantCulture)} BEGIN SELECT RAISE(ABORT,'test override rollback'); END;");
        try
        {
            await repo.SetSavedSearchOverridesAsync(lib.Id,id,2,[A(SavedSearchDisposition.Exclude),B(SavedSearchDisposition.Include)]);
            throw new InvalidOperationException("expected override rollback");
        }
        catch(SqliteException) {}
        await Execute(db,"DROP TRIGGER reject_override;");
        states = (await repo.GetSavedSearchOverrideStatesAsync(lib.Id,id,2,[a.Id,b.Id]))!;
        Require(states[0].Disposition == SavedSearchDisposition.Include &&
            states[1].Disposition == SavedSearchDisposition.Exclude, "fault rollback");
        var undone = await repo.UndoSavedSearchOverridesAsync(applied.Undo!);
        Require(undone.Status == SavedSearchWriteStatus.Applied && undone.Revision == 3 && await Count(db) == 0,
            "undo exact prior states");
        Require((await repo.UndoSavedSearchOverridesAsync(applied.Undo!)).Status == SavedSearchWriteStatus.Conflict,
            "undo replay refused");
        var redo = await repo.UndoSavedSearchOverridesAsync(undone.Undo!);
        Require(redo.Revision == 4 && await Count(db) == 2,"undo receipt reversible");
        LibraryDatabase.ClearPools();
        repo = new LibraryRepository(new LibraryDatabase(db.DatabasePath));
        states = (await repo.GetSavedSearchOverrideStatesAsync(lib.Id,id,4,[a.Id,b.Id]))!;
        Require(states[0].Disposition == SavedSearchDisposition.Include &&
            states[1].Disposition == SavedSearchDisposition.Exclude,"reopen persisted overrides");

        // Replacement at the same path retains asset ID but increments its
        // source revision. Old overrides become ineffective and old Undo
        // cannot be applied even if the folder revision has not changed.
        await repo.UpsertAssetsAsync(lib.Id,[new AssetUpsert("a.png",11,now.AddSeconds(1))]);
        var replacement = (await repo.GetAssetAsync(lib.Id,"a.png"))!;
        Require(replacement.Id == a.Id && replacement.SourceRevision > a.SourceRevision,"source replacement fixture");
        states = (await repo.GetSavedSearchOverrideStatesAsync(lib.Id,id,4,[a.Id,b.Id]))!;
        Require(states[0].Disposition == SavedSearchDisposition.Automatic &&
            states[1].Disposition == SavedSearchDisposition.Exclude,"old override ignored");
        Require((await repo.UndoSavedSearchOverridesAsync(redo.Undo!)).Status == SavedSearchWriteStatus.AssetConflict,
            "stale source undo rejected atomically");
        var clear = await repo.SetSavedSearchOverridesAsync(lib.Id,id,4,
            [new(replacement.Id,replacement.SourceRevision,SavedSearchDisposition.Automatic)]);
        Require(clear.Revision == 5 && await Count(db) == 1,"explicit stale row cleanup");
        Require((await repo.UndoSavedSearchOverridesAsync(clear.Undo!)).Status == SavedSearchWriteStatus.Unchanged,
            "stale row cleanup undo cannot resurrect old source");

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try
        {
            await repo.SetSavedSearchOverridesAsync(lib.Id,id,5,[B(SavedSearchDisposition.Automatic)],cancelled.Token);
            throw new InvalidOperationException("expected cancellation");
        }
        catch(OperationCanceledException) {}
        Require(await Count(db) == 1,"cancelled batch unchanged");
        // Definition deletion/restore preserves remaining current exceptions.
        var deleted = await repo.DeleteSavedSearchAsync(lib.Id,id,5);
        Require(deleted.Revision == 6 && await Count(db) == 1,"delete tombstone retains overrides");
        Require(await repo.GetSavedSearchOverrideStatesAsync(lib.Id,id,6,[b.Id]) is null,"deleted scope hidden");
        Require((await repo.UndoDeleteSavedSearchAsync(lib.Id,id,6)).Revision == 7,"restore definition");
        states = (await repo.GetSavedSearchOverrideStatesAsync(lib.Id,id,7,[b.Id]))!;
        Require(states.Single().Disposition == SavedSearchDisposition.Exclude,"restore exception");
        Require(await repo.RemoveLibraryRegistrationAsync(lib.Id) && await Count(db) == 0,"library cascade");
        Console.WriteLine("[smart-835-overrides] mixed batch, conflicts, rollback, undo/replay, reopen, source revision, cancel and cascade passed");
    }
}
