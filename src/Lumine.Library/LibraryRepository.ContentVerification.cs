using Lumine.Core;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

internal sealed record ContentVerificationCandidate(long AssetId, long Revision, string RelativePath,
    long Size, long Modified, string Identity, string Witness);

public sealed partial class LibraryRepository
{
    internal async Task RequestContentVerificationAsync(long libraryId, CancellationToken token)
    {
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO library_content_verification(library_id,generation,pending)
            VALUES($library,1,1)
            ON CONFLICT(library_id) DO UPDATE SET generation=generation+1,pending=1;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal async Task<long?> ReadContentVerificationGenerationAsync(long libraryId, CancellationToken token)
    {
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT generation FROM library_content_verification WHERE library_id=$library AND pending=1;";
        command.Parameters.AddWithValue("$library", libraryId);
        var value = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        return value is long generation ? generation : null;
    }

    internal async Task<bool> CompleteContentVerificationAsync(long libraryId, long generation, CancellationToken token)
    {
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE library_content_verification SET pending=0
            WHERE library_id=$library AND generation=$generation AND pending=1;
            """;
        command.Parameters.AddWithValue("$library", libraryId);
        command.Parameters.AddWithValue("$generation", generation);
        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) == 1;
    }

    internal async Task<long> ReadContentVerificationHorizonAsync(long libraryId,CancellationToken token)
    {
        await using var connection=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command=connection.CreateCommand();
        command.CommandText="SELECT COALESCE(MAX(id),0) FROM assets WHERE library_id=$library;";
        command.Parameters.AddWithValue("$library",libraryId);
        return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false)??0L);
    }

    internal async Task<IReadOnlyList<ContentVerificationCandidate>> ReadContentVerificationPageAsync(
        long libraryId, long after, long through, int limit, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 64);
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT a.id,a.source_revision,a.relative_path,a.file_size,a.modified_at_utc_ticks,
                   t.source_identity,t.verified_content_identity
            FROM assets AS a JOIN asset_technical_metadata AS t
              ON t.asset_id=a.id AND t.source_revision=a.source_revision
            WHERE a.library_id=$library AND a.id>$after AND a.id<=$through AND t.verified_content_identity IS NOT NULL
            ORDER BY a.id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$library",libraryId);
        command.Parameters.AddWithValue("$after",after);
        command.Parameters.AddWithValue("$through",through);
        command.Parameters.AddWithValue("$limit",limit);
        var result=new List<ContentVerificationCandidate>(limit);
        await using var reader=await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while(await reader.ReadAsync(token).ConfigureAwait(false))
            result.Add(new(reader.GetInt64(0),reader.GetInt64(1),reader.GetString(2),reader.GetInt64(3),
                reader.GetInt64(4),reader.GetString(5),reader.GetString(6)));
        return result;
    }

    internal async Task<bool> IsContentWitnessCurrentAsync(long libraryId, ContentVerificationCandidate candidate, CancellationToken token)
    {
        await using var connection=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command=connection.CreateCommand();
        command.CommandText="""
            SELECT EXISTS(SELECT 1 FROM assets AS a JOIN asset_technical_metadata AS t ON t.asset_id=a.id AND t.source_revision=a.source_revision
            WHERE a.library_id=$library AND a.id=$id AND a.source_revision=$revision AND a.relative_path=$path COLLATE BINARY
                AND a.file_size=$size AND a.modified_at_utc_ticks=$modified AND t.source_identity=$identity AND t.verified_content_identity=$witness);
            """;
        command.Parameters.AddWithValue("$library",libraryId);
        command.Parameters.AddWithValue("$id",candidate.AssetId);
        command.Parameters.AddWithValue("$revision",candidate.Revision);
        command.Parameters.AddWithValue("$path",candidate.RelativePath);
        command.Parameters.AddWithValue("$size",candidate.Size);
        command.Parameters.AddWithValue("$modified",candidate.Modified);
        command.Parameters.AddWithValue("$identity",candidate.Identity);
        command.Parameters.AddWithValue("$witness",candidate.Witness);
        return (long)(await command.ExecuteScalarAsync(token).ConfigureAwait(false)??0L)!=0;
    }

    // Guard the exact observed row. The caller holds the file read guard up
    // to completion; concurrent watcher/catalog changes make the CAS a no-op.
    internal async Task<bool> InvalidateContentWitnessAsync(long libraryId,ContentVerificationCandidate candidate,
        long actualSize,long actualModified,CancellationToken token)
    {
        await using var connection=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command=connection.CreateCommand();
        command.CommandText="""
            UPDATE assets SET source_revision=source_revision+1,width=NULL,height=NULL,format=NULL,
                file_size=$actual_size,modified_at_utc_ticks=$actual_modified,updated_at_utc_ticks=$now
            WHERE library_id=$library AND id=$id AND source_revision=$revision
                AND relative_path=$path COLLATE BINARY AND file_size=$size AND modified_at_utc_ticks=$modified
                AND EXISTS(SELECT 1 FROM asset_technical_metadata AS tm WHERE tm.asset_id=assets.id
                    AND tm.source_revision=assets.source_revision AND tm.source_identity=$identity
                    AND tm.verified_content_identity=$witness);
            """;
        command.Parameters.AddWithValue("$library",libraryId);
        command.Parameters.AddWithValue("$id",candidate.AssetId);
        command.Parameters.AddWithValue("$revision",candidate.Revision);
        command.Parameters.AddWithValue("$path",candidate.RelativePath);
        command.Parameters.AddWithValue("$size",candidate.Size);
        command.Parameters.AddWithValue("$modified",candidate.Modified);
        command.Parameters.AddWithValue("$identity",candidate.Identity);
        command.Parameters.AddWithValue("$witness",candidate.Witness);
        command.Parameters.AddWithValue("$actual_size",actualSize);
        command.Parameters.AddWithValue("$actual_modified",actualModified);
        command.Parameters.AddWithValue("$now",DateTime.UtcNow.Ticks);
        return await command.ExecuteNonQueryAsync(token).ConfigureAwait(false)==1;
    }
}
