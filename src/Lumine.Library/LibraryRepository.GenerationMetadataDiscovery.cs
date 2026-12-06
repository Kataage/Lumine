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
    IReadOnlyList<GenerationMetadataDiscoveryItem> Items)
{
    // In a scoped page Scanned includes foreign IDs; the classifications do not.
    public int Matched => Current + Disabled + Unsupported + Conflicting + Items.Count;
}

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

    internal static readonly string GenerationMetadataWindowSql = BuildWindowSql();

    // Materialize a bounded global rowid window BEFORE filtering by library.
    // Only the active IDs enter metadata joins. One sentinel carries the last
    // visited global ID and count even when there were zero matching rows.
    // No new index, no schema change and no per-library full sort.
    private static string BuildWindowSql()
    {
        string sql=GenerationMetadataDiscoverySql;
        string projection=sql.Replace("END AS cache_state","END AS cache_state, 0 AS kind",StringComparison.Ordinal)
            .Replace("FROM assets AS a","FROM page AS p CROSS JOIN assets AS a ON a.id = p.id",StringComparison.Ordinal)
            .Replace("WHERE a.id > $after AND a.id <= $through","WHERE p.library_id = $library",StringComparison.Ordinal);
        int tail=projection.IndexOf("ORDER BY a.id",StringComparison.Ordinal);
        if(tail<0 || !projection.Contains("0 AS kind",StringComparison.Ordinal) ||
            !projection.Contains("FROM page AS p",StringComparison.Ordinal) ||
            !projection.Contains("WHERE p.library_id = $library",StringComparison.Ordinal))
            throw new InvalidOperationException("Generation discovery window SQL anchors changed.");
        return """
            WITH page AS MATERIALIZED (
                SELECT id, library_id FROM assets
                WHERE id > $after AND id <= $through
                ORDER BY id LIMIT $limit
            )
            """+"\n"+projection[..tail]+"""
            UNION ALL
            SELECT COALESCE(MAX(id), $after), NULL, NULL, NULL, NULL, NULL, NULL,
                   NULL, NULL, COUNT(*), 1
            FROM page
            ORDER BY 11, 1; -- sentinel kind, then asset ID (compound SELECT ordinals)
            """;
    }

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
    public Task<GenerationMetadataDiscoveryPage> DiscoverGenerationMetadataAsync(
        long afterId, long throughId, int limit = MaxGenerationMetadataDiscoveryPageSize,
        CancellationToken token = default) =>
        DiscoverGenerationMetadataCoreAsync(afterId, throughId, limit, null, false, token);

    // Both scoped variants advance over the identical bounded global ID window.
    // The global variant filters on the client; the materialized variant only
    // joins active rows. Neither assumes physical SQLite visited-row counters.
    public Task<GenerationMetadataDiscoveryPage> DiscoverScopedGenerationMetadataAsync(
        long libraryId, long afterId, long throughId, int limit, bool useWindow,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        return DiscoverGenerationMetadataCoreAsync(afterId, throughId, limit, libraryId, useWindow, token);
    }

    private async Task<GenerationMetadataDiscoveryPage> DiscoverGenerationMetadataCoreAsync(
        long afterId, long throughId, int limit, long? scope, bool useWindow, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughId, afterId);
        if (limit is < 1 or > MaxGenerationMetadataDiscoveryPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if (afterId == throughId) return new(throughId, true, 0, 0, 0, 0, 0, []);
        await using var connection = await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = useWindow ? GenerationMetadataWindowSql : GenerationMetadataDiscoverySql;
        if(useWindow) command.Parameters.AddWithValue("$library", scope!.Value);
        command.Parameters.AddWithValue("$after", afterId);
        command.Parameters.AddWithValue("$through", throughId);
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$contract", GenerationMetadataVersions.ContractVersion);
        command.Parameters.AddWithValue("$parser", GenerationMetadataVersions.ParserVersion);
        var items = new List<GenerationMetadataDiscoveryItem>(limit);
        int scanned = 0, current = 0, disabled = 0, unsupported = 0, conflicting = 0;
        long last = afterId;
        bool sentinelSeen = false;
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (sentinelSeen) throw new InvalidDataException("Generation discovery row after sentinel.");
            if (useWindow && reader.GetInt32(10) == 1)
            {
                long end = reader.GetInt64(0);
                int count = reader.GetInt32(9);
                if (count < scanned || count > limit || end < last || end > throughId ||
                    (count == 0 ? end != afterId : end <= afterId))
                    throw new InvalidDataException("Invalid generation discovery window sentinel.");
                scanned = count;
                last = end;
                sentinelSeen = true;
                continue;
            }
            last = reader.GetInt64(0);
            scanned++;
            if (scope is { } library && reader.GetInt64(1) != library)
            {
                if(useWindow) throw new InvalidDataException("Foreign generation discovery row in scoped window.");
                continue;
            }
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
        if(useWindow && !sentinelSeen) throw new InvalidDataException("Missing generation discovery window sentinel.");
        bool completed = scanned < limit || last == throughId;
        return new(completed ? throughId : last, completed, scanned, current, disabled, unsupported, conflicting,
            items.AsReadOnly());
    }
}
