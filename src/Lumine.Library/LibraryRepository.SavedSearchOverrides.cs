using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public sealed partial class LibraryRepository
{
    public const int MaxSavedSearchOverrideBatch = 256;
    // A folder may contain more images dynamically. Only explicit exceptions
    // are bounded; ordinary query membership is never materialized here.
    public const int MaxSavedSearchOverrides = 100_000;

    public Task<SavedSearchOverrideResult> SetSavedSearchOverridesAsync(long libraryId, long id,
        long expectedRevision, IReadOnlyList<SavedSearchOverrideChange> changes,
        CancellationToken cancellationToken = default)
    {
        ValidateSavedSearchIdentity(libraryId, id, expectedRevision);
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count is < 1 or > MaxSavedSearchOverrideBatch)
            throw new ArgumentException("Saved search override batch size.", nameof(changes));
        var snapshot = changes.ToArray();
        if (snapshot.Length != changes.Count || snapshot.Length is < 1 or > MaxSavedSearchOverrideBatch)
            throw new ArgumentException("Invalid saved search override batch.", nameof(changes));
        var unique = new HashSet<long>();
        foreach (var change in snapshot)
        {
            if (change is null || change.AssetId <= 0 || change.SourceRevision <= 0 ||
                !Enum.IsDefined(change.Disposition) || !unique.Add(change.AssetId))
                throw new ArgumentException("Invalid or duplicate saved search override.", nameof(changes));
        }
        return ApplySavedSearchOverridesAsync(libraryId, id, expectedRevision, snapshot, cancellationToken);
    }

    // Undo is intentionally a bounded in-memory capability from a successful
    // write. No persistent, unbounded history and no blind retry on conflict.
    public Task<SavedSearchOverrideResult> UndoSavedSearchOverridesAsync(SavedSearchOverrideUndo undo,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(undo);
        cancellationToken.ThrowIfCancellationRequested();
        if(!string.Equals(_database.DatabasePath,undo.DatabasePath,StringComparison.Ordinal))
            return Task.FromResult(new SavedSearchOverrideResult(SavedSearchWriteStatus.Conflict));
        ValidateSavedSearchIdentity(undo.LibraryId,undo.SavedSearchId,undo.Revision);
        return ApplySavedSearchOverridesAsync(undo.LibraryId,undo.SavedSearchId,undo.Revision,
            undo.Previous.ToArray(),cancellationToken,undo.CatalogIdentity);
    }

    // Read a bounded set of current states for selected assets. Missing or
    // replaced assets are absent, never misrepresented as Automatic.
    public async Task<IReadOnlyList<SavedSearchOverrideState>?> GetSavedSearchOverrideStatesAsync(
        long libraryId, long id, long expectedRevision, IReadOnlyList<long> assetIds,
        CancellationToken cancellationToken = default)
    {
        ValidateSavedSearchIdentity(libraryId, id, expectedRevision);
        ArgumentNullException.ThrowIfNull(assetIds);
        if (assetIds.Count is < 1 or > MaxSavedSearchOverrideBatch)
            throw new ArgumentException("Saved search override read batch size.", nameof(assetIds));
        var ids = assetIds.ToArray();
        if (ids.Length is < 1 or > MaxSavedSearchOverrideBatch ||
            ids.Any(x => x <= 0) || ids.Distinct().Count() != ids.Length)
            throw new ArgumentException("Invalid saved search override read batch.", nameof(assetIds));

        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction(deferred: true);
        if (await SavedSearchRevisionAsync(connection, transaction, libraryId, id, false, cancellationToken)
            .ConfigureAwait(false) != expectedRevision) return null;
        var states = new List<SavedSearchOverrideState>(ids.Length);
        await using var command = CreateSavedSearchOverrideReadCommand(connection, transaction, libraryId, id);
        foreach (long assetId in ids)
        {
            var row = await ReadSavedSearchOverrideAsync(command, assetId, cancellationToken).ConfigureAwait(false);
            if (row is not null)
                states.Add(new(assetId, row.SourceRevision, row.EffectiveDisposition));
        }
        transaction.Commit();
        return states.AsReadOnly();
    }

    private sealed record SavedSearchOverrideRow(long SourceRevision, long? StoredRevision,
        SavedSearchDisposition StoredDisposition)
    {
        internal SavedSearchDisposition EffectiveDisposition =>
            StoredRevision == SourceRevision ? StoredDisposition : SavedSearchDisposition.Automatic;
    }

    private static SqliteCommand CreateSavedSearchOverrideReadCommand(SqliteConnection connection,
        SqliteTransaction transaction, long libraryId, long id)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT a.source_revision,o.source_revision,o.disposition
            FROM assets a LEFT JOIN saved_search_override o
              ON o.saved_search_id=$id AND o.asset_id=a.id
            WHERE a.library_id=$library AND a.id=$asset;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.Add("$asset", SqliteType.Integer);
        return command;
    }

    private static async Task<SavedSearchOverrideRow?> ReadSavedSearchOverrideAsync(SqliteCommand command,
        long assetId, CancellationToken token)
    {
        command.Parameters["$asset"].Value = assetId;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false)) return null;
        long source = reader.GetInt64(0);
        if (reader.IsDBNull(1))
            return new(source, null, SavedSearchDisposition.Automatic);
        var disposition = (SavedSearchDisposition)reader.GetInt64(2);
        if (disposition is not (SavedSearchDisposition.Include or SavedSearchDisposition.Exclude))
            throw new InvalidDataException("Invalid saved search override disposition.");
        return new(source, reader.GetInt64(1), disposition);
    }

    private async Task<SavedSearchOverrideResult> ApplySavedSearchOverridesAsync(long libraryId, long id,
        long expectedRevision, SavedSearchOverrideChange[] changes, CancellationToken token,
        string? expectedCatalogIdentity=null)
    {
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        string catalogIdentity=await ReadSavedSearchCatalogIdentityAsync(connection,transaction,token).ConfigureAwait(false);
        if(expectedCatalogIdentity is not null&&!string.Equals(expectedCatalogIdentity,catalogIdentity,StringComparison.Ordinal))
            return new(SavedSearchWriteStatus.Conflict);
        if (await SavedSearchRevisionAsync(connection, transaction, libraryId, id, false, token)
            .ConfigureAwait(false) != expectedRevision)
            return new(SavedSearchWriteStatus.Conflict);

        // Validate every member before writing. Count physical rows (including
        // stale revisions), not just effective overrides. A rejected operation
        // does not modify the folder revision or a subset of the batch.
        var previous = new List<SavedSearchOverrideChange>(changes.Length);
        var writes = new List<SavedSearchOverrideChange>(changes.Length);
        int delta = 0;
        await using (var read = CreateSavedSearchOverrideReadCommand(connection, transaction, libraryId, id))
        {
            foreach (var change in changes)
            {
                token.ThrowIfCancellationRequested();
                var row = await ReadSavedSearchOverrideAsync(read, change.AssetId, token).ConfigureAwait(false);
                if (row is null || row.SourceRevision != change.SourceRevision)
                    return new(SavedSearchWriteStatus.AssetConflict);
                if (row.EffectiveDisposition == change.Disposition &&
                    !(change.Disposition == SavedSearchDisposition.Automatic && row.StoredRevision.HasValue))
                    continue;

                previous.Add(new(change.AssetId, change.SourceRevision, row.EffectiveDisposition));
                writes.Add(change);
                if (change.Disposition == SavedSearchDisposition.Automatic)
                    delta--;
                else if (!row.StoredRevision.HasValue)
                    delta++;
            }
        }
        if (writes.Count == 0) return new(SavedSearchWriteStatus.Unchanged, expectedRevision);
        if (delta > 0)
        {
            await using var count = connection.CreateCommand();
            count.Transaction = transaction;
            count.CommandText = "SELECT count(*) FROM saved_search_override WHERE saved_search_id=$id;";
            count.Parameters.AddWithValue("$id", id);
            long current = Convert.ToInt64(await count.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
            if (current + delta > MaxSavedSearchOverrides)
                return new(SavedSearchWriteStatus.LimitReached);
        }

        await using (var upsert = connection.CreateCommand())
        await using (var delete = connection.CreateCommand())
        {
            upsert.Transaction = delete.Transaction = transaction;
            upsert.CommandText = """
                INSERT INTO saved_search_override(saved_search_id,asset_id,source_revision,disposition)
                VALUES($id,$asset,$source,$disposition)
                ON CONFLICT(saved_search_id,asset_id) DO UPDATE SET
                    source_revision=excluded.source_revision,disposition=excluded.disposition;
                """;
            delete.CommandText = "DELETE FROM saved_search_override WHERE saved_search_id=$id AND asset_id=$asset;";
            foreach (var cmd in new[] { upsert, delete })
            {
                cmd.Parameters.AddWithValue("$id", id);
                cmd.Parameters.Add("$asset", SqliteType.Integer);
            }
            upsert.Parameters.Add("$source", SqliteType.Integer);
            upsert.Parameters.Add("$disposition", SqliteType.Integer);
            foreach (var change in writes)
            {
                token.ThrowIfCancellationRequested();
                var cmd = change.Disposition == SavedSearchDisposition.Automatic ? delete : upsert;
                cmd.Parameters["$asset"].Value = change.AssetId;
                if (ReferenceEquals(cmd, upsert))
                {
                    upsert.Parameters["$source"].Value = change.SourceRevision;
                    upsert.Parameters["$disposition"].Value = (int)change.Disposition;
                }
                if (await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                    throw new InvalidOperationException("Saved search override write lost its guarded row.");
            }
        }
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE saved_search SET revision=revision+1,updated_at_utc_ticks=$now
            WHERE library_id=$library AND id=$id AND deleted=0 AND revision=$expected;
            """;
        BindSavedSearchIdentity(update, libraryId, id, expectedRevision);
        update.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        if (await update.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
            return new(SavedSearchWriteStatus.Conflict);

        // Allocate the immutable receipt before committing; the caller owns
        // at most one bounded undo token for its last successful action.
        long revision = expectedRevision + 1;
        var receipt = new SavedSearchOverrideUndo(_database.DatabasePath,catalogIdentity,libraryId, id, revision, previous.AsReadOnly());
        token.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied, revision, receipt);
    }
}
