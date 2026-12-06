using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lumine.Core;
using Lumine.Core.GenerationMetadata;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

// Explicit source-generated metadata contract; no reflection serializer in NativeAOT.
[JsonSerializable(typeof(MetadataDocument))]
internal partial class GenerationMetadataJsonContext : JsonSerializerContext { }

// Optimistic refresh token is obtained with the document in one SQLite read snapshot.
public sealed record GenerationMetadataCacheEntry(MetadataDocument Document, long CacheRevision)
{
    // Derived from the persisted encoding in the same read snapshot, not writer policy.
    public bool IsCompressed { get; init; }
}

// Completed successful save only. Commit includes any SQLite automatic
// checkpoint work and host scheduling; it does not isolate a disk flush.
public readonly record struct GenerationMetadataPersistenceTiming(
    double ValidateMs, double SerializeMs, double CompressMs, double OpenMs,
    double BeginMs, double PrepareMs, double ExecuteMs, double CommitMs)
{
    public double TotalMs => ValidateMs+SerializeMs+CompressMs+OpenMs+BeginMs+PrepareMs+ExecuteMs+CommitMs;
}

public sealed partial class LibraryRepository
{
    // Storage ceiling (including JSON escaping and repeated evidence), not a process RAM guarantee.
    public const int MaxGenerationMetadataDocumentBytes = 64 * 1024 * 1024;

    private static bool IsFastGenerationStamp(SourceStamp source)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(source.LibraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(source.AssetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(source.Revision);
        ArgumentOutOfRangeException.ThrowIfNegative(source.Size);
        return FileSourceIdentityProbe.IsValid(source.Identity) &&
            FileSourceIdentityProbe.GetKind(source.Identity!) != FileSourceIdentityKind.Sha256 &&
            string.Equals(source.Identity, FileSourceIdentityProbe.Normalize(source.Identity!), StringComparison.Ordinal);
    }

    private static void BindGenerationStamp(SqliteCommand command, SourceStamp source)
    {
        command.Parameters.AddWithValue("$library", source.LibraryId);
        command.Parameters.AddWithValue("$asset", source.AssetId);
        command.Parameters.AddWithValue("$revision", source.Revision);
        command.Parameters.AddWithValue("$size", source.Size);
        command.Parameters.AddWithValue("$modified", source.ModifiedUtcTicks);
        command.Parameters.AddWithValue("$identity", source.Identity!);
        command.Parameters.AddWithValue("$contract", GenerationMetadataVersions.ContractVersion);
        command.Parameters.AddWithValue("$parser", GenerationMetadataVersions.ParserVersion);
    }

    // A current technical identity takes precedence. If none exists, an independently
    // guarded generation row supplies its own identity. The caller must validate the
    // exact fast stamp against the source handle; stat-only matches are never enough.
    // This API never opens a source file.
    public async Task<MetadataDocument?> GetGenerationMetadataAsync(
        SourceStamp source, CancellationToken cancellationToken = default) =>
        (await GetGenerationMetadataEntryAsync(source, cancellationToken).ConfigureAwait(false))?.Document;

    public Task<GenerationMetadataCacheEntry?> GetGenerationMetadataEntryAsync(
        SourceStamp source, CancellationToken cancellationToken = default) =>
        GetGenerationMetadataEntryCoreAsync(source, null, cancellationToken);

    // Independent read/refresh uses the same path and enabled-state guard as its write.
    public Task<GenerationMetadataCacheEntry?> GetDiscoveredGenerationMetadataEntryAsync(
        SourceStamp source, string expectedRelativePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRelativePath);
        return GetGenerationMetadataEntryCoreAsync(source, expectedRelativePath, cancellationToken);
    }

    private async Task<GenerationMetadataCacheEntry?> GetGenerationMetadataEntryCoreAsync(
        SourceStamp source, string? discoveredPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFastGenerationStamp(source)) return null;
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT g.document, g.status, g.cache_revision, g.storage_encoding
            FROM assets AS a
            LEFT JOIN asset_technical_metadata AS t ON t.asset_id = a.id AND t.source_revision = a.source_revision
            JOIN asset_generation_metadata AS g ON g.asset_id = a.id AND g.source_revision = a.source_revision
            WHERE a.library_id = $library AND a.id = $asset AND a.source_revision = $revision
              AND a.file_size = $size AND a.modified_at_utc_ticks = $modified
              AND (t.asset_id IS NULL OR t.source_identity = $identity)
              AND g.source_size = $size AND g.source_modified_utc_ticks = $modified
              AND g.source_identity = $identity AND g.contract_version = $contract AND g.parser_version = $parser
              AND ($discovered_path IS NULL OR (
                  a.relative_path = $discovered_path COLLATE BINARY
                  AND a.extension IN ('png','jpg','jpeg','webp')
                  AND EXISTS (SELECT 1 FROM libraries AS l WHERE l.id = a.library_id AND l.is_enabled = 1)))
              AND length(g.document) BETWEEN 1 AND 67108864;
            """;
        BindGenerationStamp(command, source);
        command.Parameters.AddWithValue("$discovered_path", (object?)discoveredPath ?? DBNull.Value);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        var payload = reader.GetFieldValue<byte[]>(0);
        cancellationToken.ThrowIfCancellationRequested();
        long storageEncoding = reader.GetInt64(3);
        payload = storageEncoding switch
        {
            0 => payload,
            1 => GenerationMetadataStorageCodec.Decode(payload, cancellationToken),
            _ => throw new InvalidDataException("Unknown generation metadata storage encoding.")
        };
        var document = JsonSerializer.Deserialize(payload, GenerationMetadataJsonContext.Default.MetadataDocument)
            ?? throw new InvalidDataException("Null generation metadata document.");
        GenerationMetadataDocumentValidation.Validate(document, cancellationToken);
        if (!document.IsCurrent(source, GenerationMetadataVersions.ParserVersion) ||
            (int)document.Status != reader.GetInt32(1))
            throw new InvalidDataException("Stored generation metadata does not match its catalog envelope.");
        cancellationToken.ThrowIfCancellationRequested();
        long cacheRevision = reader.GetInt64(2);
        if (cacheRevision <= 0) throw new InvalidDataException("Invalid generation cache revision.");
        return new(document, cacheRevision) { IsCompressed = storageEncoding == 1 };
    }

    // One atomic statement, with the source stamp checked inside the write transaction.
    // Returns false for stale/unsupported identity or an already cached current result.
    // A caller must treat the supplied DTO as immutable during serialization.
    // A Ready/Missing document is a negative cache; transient read errors are not documents.
    public Task<bool> StoreGenerationMetadataAsync(
        MetadataDocument document, CancellationToken cancellationToken = default) =>
        StoreGenerationMetadataCoreAsync(document, null, cancellationToken);

    // Automatic ingestion only: caller must obtain the exact fast identity from
    // OpenReadGuard on the catalog path, verify before/after parsing, and keep that
    // handle open through the awaited COMMIT. If technical identity is absent,
    // persist the generation document and its observed identity atomically without
    // fabricating technical dimensions. Never replace a conflicting technical stamp.
    // Discovered path is matched byte-for-byte, and enabled state and format are
    // checked in the same transaction. Ordinary Store retains its stricter contract.
    public Task<bool> StoreDiscoveredGenerationMetadataAsync(MetadataDocument document,
        string expectedRelativePath, CancellationToken cancellationToken = default,
        Action<GenerationMetadataPersistenceTiming>? observeTiming = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRelativePath);
        return StoreGenerationMetadataCoreAsync(document, null, cancellationToken,
            discoveredPath: expectedRelativePath, observeTiming: observeTiming);
    }

    public Task<bool> RefreshDiscoveredGenerationMetadataAsync(MetadataDocument document,
        string expectedRelativePath, long expectedCacheRevision, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRelativePath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedCacheRevision);
        return StoreGenerationMetadataCoreAsync(document, expectedCacheRevision, cancellationToken,
            discoveredPath: expectedRelativePath);
    }

    // Diagnostic observer measures the actual successful COMMIT, not total save time.
    public async Task<(bool Stored, long CommitTicks)> StoreGenerationMetadataMeasuredAsync(
        MetadataDocument document, CancellationToken cancellationToken = default)
    {
        long ticks = 0;
        bool stored = await StoreGenerationMetadataCoreAsync(document, null, cancellationToken,
            elapsed => ticks = elapsed).ConfigureAwait(false);
        return (stored, ticks);
    }

    // Refresh only the exact row observed before parsing. No delete-first invalidation,
    // no overwrite by an older request, and no insert if the observed cache disappeared.
    public Task<bool> RefreshGenerationMetadataAsync(MetadataDocument document, long expectedCacheRevision,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(expectedCacheRevision);
        return StoreGenerationMetadataCoreAsync(document, expectedCacheRevision, cancellationToken);
    }

    private async Task<bool> StoreGenerationMetadataCoreAsync(MetadataDocument document,
        long? expectedCacheRevision, CancellationToken cancellationToken, Action<long>? commitObserver = null,
        string? discoveredPath = null, Action<GenerationMetadataPersistenceTiming>? observeTiming = null)
    {
        long phaseStart=observeTiming is null?0:Stopwatch.GetTimestamp();
        double Mark()
        {
            if(observeTiming is null)return 0;
            long now=Stopwatch.GetTimestamp();
            double elapsed=Stopwatch.GetElapsedTime(phaseStart,now).TotalMilliseconds;
            phaseStart=now;
            return elapsed;
        }
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsFastGenerationStamp(document.Source)) return false;
        GenerationMetadataDocumentValidation.Validate(document, cancellationToken);
        double validate=Mark();
        using var buffer = new GenerationMetadataStorageStream(cancellationToken);
        JsonSerializer.Serialize(buffer, document, GenerationMetadataJsonContext.Default.MetadataDocument);
        byte[] payload = buffer.ToArray();
        double serialize=Mark();
        int storageEncoding = 0;
        if (_compressGenerationMetadata &&
            GenerationMetadataStorageCodec.TryEncode(payload, cancellationToken) is { } compressed)
        {
            payload = compressed;
            storageEncoding = 1;
        }
        cancellationToken.ThrowIfCancellationRequested();
        double compress=Mark();
        await using var connection = await _database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        double open=Mark();
        using var transaction = connection.BeginTransaction();
        double begin=Mark();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO asset_generation_metadata(
                asset_id, source_revision, source_size, source_modified_utc_ticks, source_identity,
                contract_version, parser_version, status, cache_revision, document, parsed_at_utc_ticks, storage_encoding)
            SELECT a.id, a.source_revision, a.file_size, a.modified_at_utc_ticks, $identity,
                $contract, $parser, $status, 1, $document, $parsed, $encoding
            FROM assets AS a
            LEFT JOIN asset_technical_metadata AS t ON t.asset_id = a.id AND t.source_revision = a.source_revision
            WHERE a.library_id = $library AND a.id = $asset AND a.source_revision = $revision
              AND a.file_size = $size AND a.modified_at_utc_ticks = $modified
              AND (t.source_identity = $identity OR ($discovered_path IS NOT NULL AND t.asset_id IS NULL))
              AND ($discovered_path IS NULL OR (
                  a.relative_path = $discovered_path COLLATE BINARY
                  AND a.extension IN ('png','jpg','jpeg','webp')
                  AND EXISTS (SELECT 1 FROM libraries AS l WHERE l.id = a.library_id AND l.is_enabled = 1)))
              AND ($expected_cache IS NULL OR EXISTS (
                  SELECT 1 FROM asset_generation_metadata AS g
                  WHERE g.asset_id = a.id AND g.source_revision = a.source_revision
                    AND g.source_size = $size AND g.source_modified_utc_ticks = $modified
                    AND g.source_identity = $identity AND g.contract_version = $contract
                    AND g.parser_version = $parser AND g.cache_revision = $expected_cache))
            ON CONFLICT(asset_id) DO UPDATE SET
                source_revision = excluded.source_revision, source_size = excluded.source_size,
                source_modified_utc_ticks = excluded.source_modified_utc_ticks,
                source_identity = excluded.source_identity, contract_version = excluded.contract_version,
                parser_version = excluded.parser_version, status = excluded.status,
                cache_revision = asset_generation_metadata.cache_revision + 1,
                document = excluded.document, parsed_at_utc_ticks = excluded.parsed_at_utc_ticks,
                storage_encoding = excluded.storage_encoding
            WHERE asset_generation_metadata.cache_revision < 9223372036854775807
              AND ($discovered_path IS NULL OR (
                  asset_generation_metadata.contract_version <= excluded.contract_version
                  AND asset_generation_metadata.parser_version <= excluded.parser_version))
              AND (
                ($expected_cache IS NULL AND (
                  asset_generation_metadata.source_revision < excluded.source_revision
                  OR (asset_generation_metadata.source_revision = excluded.source_revision
                    AND asset_generation_metadata.source_size = excluded.source_size
                    AND asset_generation_metadata.source_modified_utc_ticks = excluded.source_modified_utc_ticks
                    AND asset_generation_metadata.source_identity = excluded.source_identity
                    AND asset_generation_metadata.contract_version <= excluded.contract_version
                    AND asset_generation_metadata.parser_version <= excluded.parser_version
                    AND (asset_generation_metadata.contract_version < excluded.contract_version
                         OR asset_generation_metadata.parser_version < excluded.parser_version))
                ))
                OR ($expected_cache IS NOT NULL
                    AND asset_generation_metadata.cache_revision = $expected_cache
                    AND asset_generation_metadata.source_revision = excluded.source_revision
                    AND asset_generation_metadata.source_size = excluded.source_size
                    AND asset_generation_metadata.source_modified_utc_ticks = excluded.source_modified_utc_ticks
                    AND asset_generation_metadata.source_identity = excluded.source_identity
                    AND asset_generation_metadata.contract_version = excluded.contract_version
                    AND asset_generation_metadata.parser_version = excluded.parser_version)
              );
            """;
        BindGenerationStamp(command, document.Source);
        command.Parameters.AddWithValue("$discovered_path", (object?)discoveredPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$expected_cache", (object?)expectedCacheRevision ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (int)document.Status);
        command.Parameters.Add("$document", SqliteType.Blob).Value = payload;
        command.Parameters.AddWithValue("$encoding", storageEncoding);
        command.Parameters.AddWithValue("$parsed", DateTimeOffset.UtcNow.UtcDateTime.Ticks);
        double prepare=Mark();
        int affected = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        double execute=Mark();
        if (affected != 1)
        {
            transaction.Rollback();
            return false;
        }
        long started = commitObserver is null ? 0 : Stopwatch.GetTimestamp();
        transaction.Commit();
        if (commitObserver is not null) commitObserver(Stopwatch.GetElapsedTime(started).Ticks);
        double commit=Mark();
        observeTiming?.Invoke(new(validate,serialize,compress,open,begin,prepare,execute,commit));
        return true;
    }

    private sealed class GenerationMetadataStorageStream(CancellationToken token) : MemoryStream
    {
        private void Check(int count)
        {
            token.ThrowIfCancellationRequested();
            if (count < 0 || Position > MaxGenerationMetadataDocumentBytes - (long)count)
                throw new InvalidDataException("Generation metadata exceeds the storage ceiling.");
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            Check(count);
            base.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Check(buffer.Length);
            base.Write(buffer);
        }
        public override void WriteByte(byte value)
        {
            Check(1);
            base.WriteByte(value);
        }
    }
}
