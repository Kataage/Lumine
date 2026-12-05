using Lumine.Core.GenerationMetadata;

namespace Lumine.Library;

public enum GenerationMetadataDiscoveryKind
{
    NeedsIdentity,
    NeedsExtraction
}

// A lightweight catalog hint, not authorization to open or write a source.
// The consumer must revalidate the exact source stamp and enabled library.
public sealed record GenerationMetadataDiscoveryItem(
    SourceStamp Source, string RelativePath, GenerationMetadataDiscoveryKind Kind);

public sealed record GenerationMetadataDiscoveryPage(
    long NextAfterId, bool Completed, int Scanned,
    int Current, int Disabled, int Unsupported, int Conflicting,
    IReadOnlyList<GenerationMetadataDiscoveryItem> Items);

public sealed partial class LibraryRepository
{
    public const int MaxGenerationMetadataDiscoveryPageSize = 128;

    // Shared with NativeAOT diagnostic EXPLAIN; no alternate query to benchmark.
    internal const string GenerationMetadataDiscoverySql = """
            SELECT a.id, a.library_id, a.relative_path, a.extension,
                   a.source_revision, a.file_size, a.modified_at_utc_ticks,
                   COALESCE(t.source_identity, CASE WHEN g.source_revision = a.source_revision
                       AND g.source_size = a.file_size AND g.source_modified_utc_ticks = a.modified_at_utc_ticks
                       THEN g.source_identity END),
                   l.is_enabled,
                   CASE
                     WHEN g.asset_id IS NULL THEN 0
                     WHEN g.contract_version > $contract OR g.parser_version > $parser THEN 3
                     WHEN g.source_revision = a.source_revision
                      AND g.source_size = a.file_size AND g.source_modified_utc_ticks = a.modified_at_utc_ticks
                      AND (t.asset_id IS NULL OR g.source_identity = t.source_identity)
                      AND g.contract_version = $contract AND g.parser_version = $parser THEN 1
                     WHEN g.cache_revision < 9223372036854775807 AND (
                        g.source_revision < a.source_revision OR (
                          g.source_revision = a.source_revision AND g.source_size = a.file_size
                          AND g.source_modified_utc_ticks = a.modified_at_utc_ticks
                          AND (t.asset_id IS NULL OR g.source_identity = t.source_identity)
                          AND g.contract_version <= $contract AND g.parser_version <= $parser
                          AND (g.contract_version < $contract OR g.parser_version < $parser)
                        )) THEN 0
                     ELSE 2
                   END AS cache_state
            FROM assets AS a
            JOIN libraries AS l ON l.id = a.library_id
            LEFT JOIN asset_technical_metadata AS t ON t.asset_id = a.id AND t.source_revision = a.source_revision
            LEFT JOIN asset_generation_metadata AS g ON g.asset_id = a.id
            WHERE a.id > $after AND a.id <= $through
            ORDER BY a.id
            LIMIT $limit;
            """;

    // Fixed sweep horizon. New IDs and changes to already visited IDs are
    // rediscovered in the next sweep. No long-lived read transaction or queue.
    public async Task<long> GetGenerationMetadataDiscoveryHorizonAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(id), 0) FROM assets;";
        return Convert.ToInt64(await command.ExecuteScalarAsync(token).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
    }

    // Bound the *visited* asset rows, not just the returned missing rows.
    // PK keyset range and one-to-one PK joins; no JSON BLOB read, no file I/O.
    // Current means envelope-current only: this is not a cache integrity audit.
    public async Task<GenerationMetadataDiscoveryPage> DiscoverGenerationMetadataAsync(
        long afterId, long throughId, int limit = MaxGenerationMetadataDiscoveryPageSize,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughId, afterId);
        if (limit is < 1 or > MaxGenerationMetadataDiscoveryPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if (afterId == throughId) return new(throughId, true, 0, 0, 0, 0, 0, []);
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = GenerationMetadataDiscoverySql;
        command.Parameters.AddWithValue("$after", afterId);
        command.Parameters.AddWithValue("$through", throughId);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$contract", GenerationMetadataVersions.ContractVersion);
        command.Parameters.AddWithValue("$parser", GenerationMetadataVersions.ParserVersion);
        var items = new List<GenerationMetadataDiscoveryItem>(limit);
        int scanned = 0, current = 0, disabled = 0, unsupported = 0, conflicting = 0;
        long last = afterId;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            last = reader.GetInt64(0);
            scanned++;
            if (reader.GetInt64(8) == 0) { disabled++; continue; }
            if (reader.GetString(3) is not ("png" or "jpg" or "jpeg" or "webp"))
            { unsupported++; continue; }
            var stamp = new SourceStamp(reader.GetInt64(1), last, reader.GetInt64(4),
                reader.GetInt64(5), reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetString(7));
            int state = reader.GetInt32(9);
            // Never automatically downgrade future versions, even for a newer source.
            if (state == 3) { conflicting++; continue; }
            if (!IsFastGenerationStamp(stamp))
            {
                items.Add(new(stamp, reader.GetString(2), GenerationMetadataDiscoveryKind.NeedsIdentity));
                continue;
            }
            if (state == 1) { current++; continue; }
            if (state == 2) { conflicting++; continue; }
            items.Add(new(stamp, reader.GetString(2), GenerationMetadataDiscoveryKind.NeedsExtraction));
        }
        token.ThrowIfCancellationRequested();
        bool completed = scanned < limit || last == throughId;
        return new(completed ? throughId : last, completed, scanned, current, disabled, unsupported, conflicting,
            items.AsReadOnly());
    }
}
