using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public sealed partial class LibraryRepository
{
    public const int MaxSavedSearchesPerLibrary = 256;
    private const int MaxSavedSearchNameLength = 128;

    private static (string Name, string Key) NormalizeSavedSearchName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 512 || name.Any(char.IsControl))
            throw new ArgumentException("Invalid saved search name.", nameof(name));
        string display = name.Trim().Normalize(NormalizationForm.FormC);
        string key = display.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
        if (display.Length is < 1 or > MaxSavedSearchNameLength || key.Length is < 1 or > 512)
            throw new ArgumentException("Saved search name exceeds its budget.", nameof(name));
        return (display, key);
    }

    private static SavedSearchSummary ReadSavedSearchSummary(SqliteDataReader reader) =>
        new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3),
            new DateTimeOffset(reader.GetInt64(4), TimeSpan.Zero),
            new DateTimeOffset(reader.GetInt64(5), TimeSpan.Zero));

    public async Task<IReadOnlyList<SavedSearchSummary>> ListSavedSearchesAsync(long libraryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        // Sidebar summary only: neither BLOB decoding nor per-folder count.
        // Fetch one extra row to fail closed on a malformed over-limit DB.
        command.CommandText = """
            SELECT id,library_id,name,revision,created_at_utc_ticks,updated_at_utc_ticks
            FROM saved_search WHERE library_id=$library AND deleted=0
            ORDER BY name_key,id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$limit", MaxSavedSearchesPerLibrary + 1);
        var results = new List<SavedSearchSummary>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (results.Count == MaxSavedSearchesPerLibrary)
                throw new InvalidDataException("Saved search count exceeds its limit.");
            results.Add(ReadSavedSearchSummary(reader));
        }
        return results.AsReadOnly();
    }

    // The single bounded persisted deletion is discoverable after restart.
    // No query payload is decoded just to show the Undo affordance.
    public async Task<SavedSearchSummary?> GetDeletedSavedSearchAsync(long libraryId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,library_id,name,revision,created_at_utc_ticks,updated_at_utc_ticks
            FROM saved_search WHERE library_id=$library AND deleted=1;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadSavedSearchSummary(reader) : null;
    }

    // Rename does not decode/re-encode the payload or touch exceptions. An
    // unknown-version definition remains recoverable for management.
    public async Task<SavedSearchWriteResult> RenameSavedSearchAsync(long libraryId, long id,
        long expectedRevision, string name, CancellationToken cancellationToken = default)
    {
        ValidateSavedSearchIdentity(libraryId, id, expectedRevision);
        var normalized = NormalizeSavedSearchName(name);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        if (await SavedSearchRevisionAsync(connection, transaction, libraryId, id, false, cancellationToken)
            .ConfigureAwait(false) != expectedRevision)
            return new(SavedSearchWriteStatus.Conflict);
        if (await SavedSearchNameExistsAsync(connection, transaction, libraryId, id, normalized.Key,
            cancellationToken).ConfigureAwait(false) != 0)
            return new(SavedSearchWriteStatus.NameConflict);
        var undo = await CaptureSavedSearchDefinitionUndoAsync(connection,transaction,libraryId,id,
            expectedRevision,readPayload: false,cancellationToken).ConfigureAwait(false);
        if (undo is null) return new(SavedSearchWriteStatus.Conflict);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE saved_search SET name=$name,name_key=$key,revision=revision+1,updated_at_utc_ticks=$now
            WHERE library_id=$library AND id=$id AND revision=$expected AND deleted=0;
            """;
        BindSavedSearchIdentity(command, libraryId, id, expectedRevision);
        command.Parameters.AddWithValue("$name", normalized.Name);
        command.Parameters.AddWithValue("$key", normalized.Key);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            return new(SavedSearchWriteStatus.Conflict);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied, id, expectedRevision + 1) { Undo = undo };
    }

    public async Task<SavedSearchDefinition?> GetSavedSearchAsync(long libraryId, long id,
        CancellationToken cancellationToken = default)
    {
        var scope=await OpenSavedSearchScopeAsync(libraryId,id,cancellationToken).ConfigureAwait(false);
        return scope is null?null:new SavedSearchDefinition(scope.Summary,scope.Query);
    }

    private static async Task<string> ReadSavedSearchCatalogIdentityAsync(SqliteConnection connection,
        SqliteTransaction? transaction,CancellationToken token)
    {
        await using var command=connection.CreateCommand();
        command.Transaction=transaction;
        command.CommandText="SELECT identity FROM saved_search_catalog_identity WHERE singleton=1;";
        return ValidateSavedSearchCatalogIdentity(await command.ExecuteScalarAsync(token).ConfigureAwait(false));
    }

    private static string ValidateSavedSearchCatalogIdentity(object? value)
    {
        if(value is not string identity||identity.Length!=32||
            identity.Any(c=>c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
            throw new InvalidDataException("Missing or invalid saved search catalog identity.");
        return identity;
    }

    private bool IsSavedSearchScopeFromDatabase(SavedSearchScope scope) =>
        string.Equals(scope.DatabasePath,_database.DatabasePath,StringComparison.Ordinal);

    public async Task<SavedSearchScope?> OpenSavedSearchScopeAsync(long libraryId, long id,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id,library_id,name,revision,created_at_utc_ticks,updated_at_utc_ticks,
                CASE WHEN typeof(query_payload)='blob' AND length(query_payload) BETWEEN 4 AND 262144
                    THEN query_payload END,
                (SELECT identity FROM saved_search_catalog_identity WHERE singleton=1),
                EXISTS(SELECT 1 FROM saved_search_override o WHERE o.saved_search_id=saved_search.id)
            FROM saved_search WHERE library_id=$library AND id=$id AND deleted=0;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$id", id);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        if (reader.IsDBNull(6)) throw new InvalidDataException("Invalid saved search payload size or type.");
        var summary = ReadSavedSearchSummary(reader);
        var query = SavedSearchCodec.Decode((byte[])reader.GetValue(6));
        // Definition and catalog identity come from the same statement.
        return new SavedSearchScope(new SavedSearchDefinition(summary,query),_database.DatabasePath,
            ValidateSavedSearchCatalogIdentity(reader.GetValue(7)),reader.GetInt64(8)!=0);
    }

    // Cheap diagnostic for an empty scoped result. This is a separate
    // snapshot from count/page; it is not the membership security guard.
    public async Task<bool> IsSavedSearchScopeCurrentAsync(long libraryId, SavedSearchScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        if (scope.Summary.LibraryId != libraryId || !IsSavedSearchScopeFromDatabase(scope)) return false;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS(SELECT 1 FROM saved_search
                WHERE library_id=$library AND id=$id AND revision=$expected AND deleted=0
                  AND EXISTS(SELECT 1 FROM saved_search_catalog_identity WHERE singleton=1 AND identity=$catalog));
            """;
        BindSavedSearchIdentity(command, libraryId, scope.Summary.Id, scope.Summary.Revision);
        command.Parameters.AddWithValue("$catalog",scope.CatalogIdentity);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) != 0;
    }

    private static async Task<long> SavedSearchScalarAsync(SqliteConnection connection,
        SqliteTransaction transaction, string sql, long libraryId, long id, string? nameKey,
        CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$key", (object?)nameKey ?? DBNull.Value);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    private static Task<long> SavedSearchActiveCountAsync(SqliteConnection connection,
        SqliteTransaction transaction, long libraryId, CancellationToken token) =>
        SavedSearchScalarAsync(connection, transaction,
            "SELECT count(*) FROM saved_search WHERE library_id=$library AND deleted=0;",
            libraryId, 0, null, token);

    private static Task<long> SavedSearchNameExistsAsync(SqliteConnection connection,
        SqliteTransaction transaction, long libraryId, long id, string key, CancellationToken token) =>
        SavedSearchScalarAsync(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM saved_search WHERE library_id=$library AND deleted=0 AND name_key=$key AND id<>$id);",
            libraryId, id, key, token);

    public async Task<SavedSearchWriteResult> CreateSavedSearchAsync(long libraryId, string name, AssetQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        var normalized = NormalizeSavedSearchName(name);
        var payload = SavedSearchCodec.Encode(query);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        if (await SavedSearchScalarAsync(connection, transaction, "SELECT EXISTS(SELECT 1 FROM libraries WHERE id=$library);",
            libraryId, 0, null, cancellationToken).ConfigureAwait(false) == 0)
            return new(SavedSearchWriteStatus.LibraryMissing);
        if (await SavedSearchNameExistsAsync(connection, transaction, libraryId, 0, normalized.Key,
            cancellationToken).ConfigureAwait(false) != 0)
            return new(SavedSearchWriteStatus.NameConflict);
        if (await SavedSearchActiveCountAsync(connection, transaction, libraryId, cancellationToken).ConfigureAwait(false)
            >= MaxSavedSearchesPerLibrary)
            return new(SavedSearchWriteStatus.LimitReached);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO saved_search(library_id,name,name_key,query_payload,revision,created_at_utc_ticks,updated_at_utc_ticks)
            VALUES($library,$name,$key,$payload,1,$now,$now) RETURNING id;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$name", normalized.Name);
        command.Parameters.AddWithValue("$key", normalized.Key);
        command.Parameters.Add("$payload", SqliteType.Blob).Value = payload;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        long id = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        if (id <= 0) throw new InvalidOperationException("Saved search insert did not return an ID.");
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied, id, 1);
    }

    // One explicit edit replaces the saved definition, never ordinary live
    // Browse state. Both name and conditions are guarded by the same revision.
    public async Task<SavedSearchWriteResult> UpdateSavedSearchAsync(long libraryId, long id,
        long expectedRevision, string name, AssetQuery query, CancellationToken cancellationToken = default)
    {
        ValidateSavedSearchIdentity(libraryId, id, expectedRevision);
        var normalized = NormalizeSavedSearchName(name);
        var payload = SavedSearchCodec.Encode(query);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        if (await SavedSearchRevisionAsync(connection, transaction, libraryId, id, false, cancellationToken)
            .ConfigureAwait(false) != expectedRevision)
            return new(SavedSearchWriteStatus.Conflict);
        if (await SavedSearchNameExistsAsync(connection, transaction, libraryId, id, normalized.Key,
            cancellationToken).ConfigureAwait(false) != 0)
            return new(SavedSearchWriteStatus.NameConflict);
        var undo = await CaptureSavedSearchDefinitionUndoAsync(connection,transaction,libraryId,id,
            expectedRevision,readPayload: true,cancellationToken).ConfigureAwait(false);
        if (undo is null) return new(SavedSearchWriteStatus.Conflict);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE saved_search SET name=$name,name_key=$key,query_payload=$payload,
                revision=revision+1,updated_at_utc_ticks=$now
            WHERE library_id=$library AND id=$id AND deleted=0 AND revision=$expected;
            """;
        BindSavedSearchIdentity(command, libraryId, id, expectedRevision);
        command.Parameters.AddWithValue("$name", normalized.Name);
        command.Parameters.AddWithValue("$key", normalized.Key);
        command.Parameters.Add("$payload", SqliteType.Blob).Value = payload;
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            return new(SavedSearchWriteStatus.Conflict);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied, id, expectedRevision + 1) { Undo = undo };
    }

    private async Task<SavedSearchDefinitionUndo?> CaptureSavedSearchDefinitionUndoAsync(
        SqliteConnection connection,SqliteTransaction transaction,long libraryId,long id,
        long expectedRevision,bool readPayload,CancellationToken token)
    {
        string catalogIdentity=await ReadSavedSearchCatalogIdentityAsync(connection,transaction,token).ConfigureAwait(false);
        await using var command=connection.CreateCommand();
        command.Transaction=transaction;
        command.CommandText=readPayload
            ? """
              SELECT name,name_key,
                CASE WHEN typeof(query_payload)='blob' AND length(query_payload) BETWEEN 4 AND 262144
                     THEN query_payload END
              FROM saved_search WHERE library_id=$library AND id=$id AND revision=$expected AND deleted=0;
              """
            : """
              SELECT name,name_key,NULL FROM saved_search
              WHERE library_id=$library AND id=$id AND revision=$expected AND deleted=0;
              """;
        BindSavedSearchIdentity(command,libraryId,id,expectedRevision);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if(!await reader.ReadAsync(token).ConfigureAwait(false))return null;
        if(readPayload&&reader.IsDBNull(2))throw new InvalidDataException("Invalid previous saved search payload size or type.");
        // Capture raw bytes even for a structurally bounded unknown version:
        // explicit repair can be undone without silently decoding a different
        // definition. Reopening an unknown version still fails closed.
        // The writer transaction fixes the catalog identity along with
        // the prior bytes. Read it before opening the row reader.
        return new SavedSearchDefinitionUndo(_database.DatabasePath,catalogIdentity,libraryId,id,expectedRevision+1,
            reader.GetString(0),reader.GetString(1),readPayload?(byte[])reader.GetValue(2):null);
    }

    public async Task<SavedSearchWriteResult> UndoSavedSearchDefinitionAsync(SavedSearchDefinitionUndo undo,
        CancellationToken cancellationToken=default)
    {
        ArgumentNullException.ThrowIfNull(undo);
        cancellationToken.ThrowIfCancellationRequested();
        // Runtime also discards its receipt on library switch/close. This
        // path guard rejects an accidental receipt from a different catalog,
        // even if its integer IDs/revisions coincide.
        if(!string.Equals(_database.DatabasePath,undo.DatabasePath,StringComparison.Ordinal))
            return new(SavedSearchWriteStatus.Conflict);
        long libraryId=undo.LibraryId,id=undo.SavedSearchId,revision=undo.Revision;
        ValidateSavedSearchIdentity(libraryId,id,revision);
        await using var connection=await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction=connection.BeginTransaction();
        if(!string.Equals(await ReadSavedSearchCatalogIdentityAsync(connection,transaction,cancellationToken).ConfigureAwait(false),
            undo.CatalogIdentity,StringComparison.Ordinal))
            return new(SavedSearchWriteStatus.Conflict);
        if(await SavedSearchRevisionAsync(connection,transaction,libraryId,id,false,cancellationToken)
            .ConfigureAwait(false)!=revision)
            return new(SavedSearchWriteStatus.Conflict);
        if(await SavedSearchNameExistsAsync(connection,transaction,libraryId,id,undo.PreviousKey,cancellationToken)
            .ConfigureAwait(false)!=0)
            return new(SavedSearchWriteStatus.NameConflict);
        await using var command=connection.CreateCommand();
        command.Transaction=transaction;
        command.CommandText=undo.PreviousPayload is null
            ? """
              UPDATE saved_search SET name=$name,name_key=$key,revision=revision+1,updated_at_utc_ticks=$now
              WHERE library_id=$library AND id=$id AND revision=$expected AND deleted=0;
              """
            : """
              UPDATE saved_search SET name=$name,name_key=$key,query_payload=$payload,
                revision=revision+1,updated_at_utc_ticks=$now
              WHERE library_id=$library AND id=$id AND revision=$expected AND deleted=0;
              """;
        BindSavedSearchIdentity(command,libraryId,id,revision);
        command.Parameters.AddWithValue("$name",undo.PreviousName);
        command.Parameters.AddWithValue("$key",undo.PreviousKey);
        command.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.UtcTicks);
        if(undo.PreviousPayload is { } payload)command.Parameters.Add("$payload",SqliteType.Blob).Value=payload;
        if(await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false)!=1)
            return new(SavedSearchWriteStatus.Conflict);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied,id,revision+1);
    }

    private static void ValidateSavedSearchIdentity(long libraryId, long id, long revision)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        ArgumentOutOfRangeException.ThrowIfEqual(revision, long.MaxValue);
    }

    private static void BindSavedSearchIdentity(SqliteCommand command, long libraryId, long id, long revision)
    {
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$expected", revision);
    }

    private static async Task<long> SavedSearchRevisionAsync(SqliteConnection connection,
        SqliteTransaction transaction, long libraryId, long id, bool deleted, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT revision FROM saved_search WHERE library_id=$library AND id=$id AND deleted=$deleted;";
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$deleted", deleted ? 1 : 0);
        return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false), CultureInfo.InvariantCulture);
    }

    public async Task<SavedSearchWriteResult> DeleteSavedSearchAsync(long libraryId, long id, long expectedRevision,
        CancellationToken cancellationToken = default)
    {
        ValidateSavedSearchIdentity(libraryId, id, expectedRevision);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        if (await SavedSearchRevisionAsync(connection, transaction, libraryId, id, false, cancellationToken)
            .ConfigureAwait(false) != expectedRevision)
            return new(SavedSearchWriteStatus.Conflict);

        // Only the most recent deletion per library is undoable. Purge the
        // earlier tombstone and its exceptions in the same transaction.
        await using (var purge = connection.CreateCommand())
        {
            purge.Transaction = transaction;
            purge.CommandText = "DELETE FROM saved_search WHERE library_id=$library AND deleted=1;";
            purge.Parameters.AddWithValue("$library", libraryId);
            await purge.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE saved_search SET deleted=1,revision=revision+1,updated_at_utc_ticks=$now
            WHERE library_id=$library AND id=$id AND deleted=0 AND revision=$expected;
            """;
        BindSavedSearchIdentity(command, libraryId, id, expectedRevision);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            return new(SavedSearchWriteStatus.Conflict);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied, id, expectedRevision + 1);
    }

    // Restore the exact previous ID/definition and retained exceptions.
    // A name collision or full library is explicit; never overwrite another
    // definition, silently rename it, or resurrect an older deletion.
    public async Task<SavedSearchWriteResult> UndoDeleteSavedSearchAsync(long libraryId, long id,
        long deletedRevision, CancellationToken cancellationToken = default)
    {
        ValidateSavedSearchIdentity(libraryId, id, deletedRevision);
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        string key;
        await using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = """
                SELECT name_key FROM saved_search
                WHERE library_id=$library AND id=$id AND deleted=1 AND revision=$expected;
                """;
            BindSavedSearchIdentity(read, libraryId, id, deletedRevision);
            if (await read.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not string value)
                return new(SavedSearchWriteStatus.Conflict);
            key = value;
        }
        if (await SavedSearchNameExistsAsync(connection, transaction, libraryId, id, key, cancellationToken)
            .ConfigureAwait(false) != 0)
            return new(SavedSearchWriteStatus.NameConflict);
        if (await SavedSearchActiveCountAsync(connection, transaction, libraryId, cancellationToken).ConfigureAwait(false)
            >= MaxSavedSearchesPerLibrary)
            return new(SavedSearchWriteStatus.LimitReached);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE saved_search SET deleted=0,revision=revision+1,updated_at_utc_ticks=$now
            WHERE library_id=$library AND id=$id AND deleted=1 AND revision=$expected;
            """;
        BindSavedSearchIdentity(command, libraryId, id, deletedRevision);
        command.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.UtcTicks);
        if (await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) != 1)
            return new(SavedSearchWriteStatus.Conflict);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return new(SavedSearchWriteStatus.Applied, id, deletedRevision + 1);
    }
}
