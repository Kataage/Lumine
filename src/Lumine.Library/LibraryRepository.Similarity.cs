using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core;
using Lumine.Core.Similarity;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

// Cache evidence only. Extraction must hold a verified read guard through
// compare-and-publish. A persisted stamp never proves current file bytes.
public sealed record SimilaritySourceStamp(
    string CatalogIdentity, long LibraryId, long AssetId, long Revision,
    long Size, long ModifiedUtcTicks, string? Identity, string RelativePath, string RootPath);

public enum SimilaritySignatureStatus { Ready=1, Unsupported=2, Invalid=3 }

public static class SimilarityDescriptorContract
{
    // Provisional v1: the extraction module must honor this exact format.
    // Any incompatible preprocessing/algorithm requires a new version.
    public const int Version=1;
    public const int FingerprintBytes=48;

    internal static byte[] Encode(SimilarityFingerprint h)
    {
        if(!h.IsCanonical)throw new ArgumentException("Noncanonical fingerprint padding.",nameof(h));
        byte[] b=new byte[FingerprintBytes];
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0,8),h.D64);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(8,8),h.P63);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(16,8),h.P255A);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(24,8),h.P255B);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(32,8),h.P255C);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(40,8),h.P255D);
        return b;
    }
    internal static SimilarityFingerprint Decode(ReadOnlySpan<byte> b)
    {
        if(b.Length!=FingerprintBytes)throw new InvalidDataException("Invalid similarity fingerprint size.");
        var h=new SimilarityFingerprint(
            BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(0,8)),
            BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(8,8)),
            BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(16,8)),
            BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(24,8)),
            BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(32,8)),
            BinaryPrimitives.ReadUInt64LittleEndian(b.Slice(40,8)));
        if(!h.IsCanonical)throw new InvalidDataException("Invalid similarity fingerprint padding.");
        return h;
    }
}

// One explicit bounded read snapshot, detached from SQLite before return.
// No live read transaction or global cache. Never silently treat unavailable
// assets or out-of-date snapshots as complete. UI session invalidation and
// fresh source validation before actions are separate integration work.
public sealed record SimilaritySnapshotEvidence(string CatalogIdentity,long LibraryId,
    int DescriptorVersion,long Total,long Ready,long Unsupported,long Invalid,string ReadyRowsSha256);

// Historical evidence of search inputs, not a filesystem freshness token.
public sealed class SimilarityCatalogSnapshot
{
    private readonly SimilarityCandidateRow[] _rows;
    internal SimilarityCatalogSnapshot(string catalogIdentity,long libraryId,long total,
        long unsupported,long invalid,SimilarityCandidateRow[] rows)
    {
        CatalogIdentity=catalogIdentity;LibraryId=libraryId;TotalAssets=total;
        Unsupported=unsupported;Invalid=invalid;_rows=rows;
    }
    public string CatalogIdentity { get; }
    public long LibraryId { get; }
    public long TotalAssets { get; }
    public long Ready => _rows.LongLength;
    public long Unsupported { get; }
    public long Invalid { get; }
    public long Unknown => TotalAssets-Ready-Unsupported-Invalid;
    public bool AllReady => Ready==TotalAssets;

    // Only explicit review checks pay the O(ready rows) cost. The hash
    // covers canonical fixed-width row content, not physical file bytes.
    // Unknown/unsupported/invalid asset identities are not enumerated;
    // their aggregate coverage counts are included in the evidence record.
    public SimilaritySnapshotEvidence GetEvidence(CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var sha=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Feed the same canonical bytes in bounded blocks, avoiding a native
        // hash call for every small row. The final partial block is exact-sized.
        const int RowBytes=64, RowsPerBlock=64;
        Span<byte> block=stackalloc byte[RowBytes*RowsPerBlock];
        int buffered=0;
        for(int i=0;i<_rows.Length;i++)
        {
            if((i&1023)==0)token.ThrowIfCancellationRequested();
            Span<byte> data=block.Slice(buffered*RowBytes,RowBytes);
            var row=_rows[i];var h=row.Fingerprint;
            BinaryPrimitives.WriteInt64LittleEndian(data[..8],row.AssetId);
            BinaryPrimitives.WriteInt64LittleEndian(data.Slice(8,8),row.SourceRevision);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(16,8),h.D64);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(24,8),h.P63);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(32,8),h.P255A);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(40,8),h.P255B);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(48,8),h.P255C);
            BinaryPrimitives.WriteUInt64LittleEndian(data.Slice(56,8),h.P255D);
            if(++buffered==RowsPerBlock){sha.AppendData(block);buffered=0;}
        }
        token.ThrowIfCancellationRequested();
        if(buffered!=0)sha.AppendData(block[..(buffered*RowBytes)]);
        token.ThrowIfCancellationRequested();
        return new(CatalogIdentity,LibraryId,SimilarityDescriptorContract.Version,TotalAssets,Ready,
            Unsupported,Invalid,Convert.ToHexString(sha.GetHashAndReset()));
    }

    public bool ContainsReadyRevision(long assetId,long revision)
    {
        int lo=0,hi=_rows.Length-1;
        while(lo<=hi)
        {
            int m=lo+(hi-lo)/2;
            if(_rows[m].AssetId==assetId)return _rows[m].SourceRevision==revision;
            if(_rows[m].AssetId<assetId)lo=m+1;else hi=m-1;
        }
        return false;
    }

    // Caller holds the verified source guard during query extraction.
    // Original descriptor and displayed revision must match this snapshot.
    public SimilarityGeometrySearchResult SearchGeometry(long assetId,long revision,
        IReadOnlyList<SimilarityFingerprint> variants,SimilarityGeometryQueryPolicy policy,
        CancellationToken token=default)=>SearchGeometry(assetId,revision,variants,policy,null,token);

    public SimilarityGeometrySearchResult SearchGeometry(long assetId,long revision,
        IReadOnlyList<SimilarityFingerprint> variants,SimilarityGeometryQueryPolicy policy,
        SimilarityGeometryCandidate? after,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(variants);
        token.ThrowIfCancellationRequested();
        if(variants.Count is <1 or >SimilarityGeometrySearch.MaxHypotheses)
            throw new ArgumentOutOfRangeException(nameof(variants));
        var keys=variants.ToArray();
        int lo=0,hi=_rows.Length-1;
        while(lo<=hi)
        {
            int m=lo+(hi-lo)/2;
            var row=_rows[m];
            if(row.AssetId==assetId)
            {
                if(row.SourceRevision!=revision||row.Fingerprint!=keys[0])
                    throw new InvalidOperationException("Query source differs from snapshot.");
                return SimilarityGeometrySearch.Search(_rows,assetId,keys,policy,after,token);
            }
            if(row.AssetId<assetId)lo=m+1;else hi=m-1;
        }
        throw new InvalidOperationException("Query source is not ready in this snapshot.");
    }

    // Query only a ready source from THIS snapshot; callers cannot mix an
    // external fingerprint or stale query revision into the snapshot.
    public SimilarityCandidateResult Search(long assetId,SimilarityQueryPolicy policy,
        CancellationToken token=default)=>Search(assetId,policy,null,token);

    public SimilarityCandidateResult Search(long assetId,SimilarityQueryPolicy policy,
        SimilarityCandidate? after,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        int lo=0,hi=_rows.Length-1;
        while(lo<=hi)
        {
            int m=lo+(hi-lo)/2;
            if(_rows[m].AssetId==assetId)
                return SimilarityCandidateSearch.Search(_rows,assetId,_rows[m].Fingerprint,policy,after,token);
            if(_rows[m].AssetId<assetId)lo=m+1;else hi=m-1;
        }
        throw new InvalidOperationException("Query source is not ready in this snapshot.");
    }
}

public sealed partial class LibraryRepository
{
    private const int SimilarityPageSize=1024;
    // Microsoft.Data.Sqlite.GetBytes(null) can first materialize a joined
    // BLOB through GetStream. Reject invalid payloads inside SQLite instead,
    // before returning any managed byte array. Do not filter rows out: an
    // invalid eligible row must fail the snapshot rather than look complete.
    private const string SimilarityPrimaryBlobProjection="""
        CASE WHEN typeof(s.fingerprint)='blob'
             THEN CASE WHEN length(s.fingerprint)=$fingerprintBytes THEN s.fingerprint END
        END
        """;
    private const string SimilarityEligibleJoin="""
        FROM assets a
        JOIN libraries l ON l.id=a.library_id AND l.is_enabled=1
        JOIN asset_technical_metadata t ON t.asset_id=a.id
        JOIN asset_similarity_signature s ON s.asset_id=a.id
        """;

    private const string SimilarityCurrentRowsWhere="""
        WHERE a.library_id=$library
            AND t.source_revision=a.source_revision
            AND s.source_revision=a.source_revision
            AND s.source_size=a.file_size
            AND s.source_modified_utc_ticks=a.modified_at_utc_ticks
            AND s.source_identity=t.source_identity
            AND s.descriptor_version=$version
        """;

    public async Task<SimilaritySourceStamp?> GetSimilaritySourceStampAsync(long libraryId,long assetId,
        CancellationToken token=default)
    {
        var stamp=await GetSimilaritySourceForAnalysisAsync(libraryId,assetId,token).ConfigureAwait(false);
        return stamp?.Identity is not null?stamp:null;
    }

    // Missing technical identity is an explicitly incomplete stamp, never
    // sufficient to publish. Existing non-fast evidence is not replaced.
    public async Task<SimilaritySourceStamp?> GetSimilaritySourceForAnalysisAsync(long libraryId,long assetId,
        CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        return await ReadSimilaritySourceAsync(c,null,libraryId,assetId,token).ConfigureAwait(false);
    }

    private static async Task<SimilaritySourceStamp?> ReadSimilaritySourceAsync(SqliteConnection c,
        SqliteTransaction? tx,long libraryId,long assetId,CancellationToken token)
    {
        await using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT (SELECT identity FROM saved_search_catalog_identity WHERE singleton=1),
                a.source_revision,a.file_size,a.modified_at_utc_ticks,t.source_identity,a.relative_path,l.root_path
            FROM assets a JOIN libraries l ON l.id=a.library_id AND l.is_enabled=1
            LEFT JOIN asset_technical_metadata t ON t.asset_id=a.id AND t.source_revision=a.source_revision
            WHERE a.library_id=$library AND a.id=$asset;
            """;
        cmd.Parameters.AddWithValue("$library",libraryId);
        cmd.Parameters.AddWithValue("$asset",assetId);
        await using var rd=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        if(!await rd.ReadAsync(token).ConfigureAwait(false))return null;
        string? identity=rd.IsDBNull(4)?null:rd.GetString(4);
        if(identity is not null&&!IsCanonicalFastSimilarityIdentity(identity))return null;
        return new(ValidateSavedSearchCatalogIdentity(rd.GetValue(0)),libraryId,assetId,rd.GetInt64(1),
            rd.GetInt64(2),rd.GetInt64(3),identity,rd.GetString(5),rd.GetString(6));
    }
    // A single short catalog read snapshot for the two sources, including
    // catalog identity, root, paths, revisions, stats and technical identity.
    // Called while both source handles remain read-guarded. Historical
    // evidence only; subsequent user actions require their own fresh guard.
    public async Task<bool> AreSimilarityPairSourcesCurrentAsync(SimilaritySourceStamp left,
        SimilaritySourceStamp right,CancellationToken token=default)
    {
        return await CheckSimilarityPairCatalogAsync(left,right,false,token).ConfigureAwait(false);
    }

    // Only for read-only observation of explicitly selected encoded files.
    // An incomplete stamp must still be incomplete in the final snapshot.
    // Caller independently verifies fresh identities under held guards.
    // This does not authorize signature publication or a user-data mutation.
    public Task<bool> AreExactPairCatalogStampsCurrentAsync(SimilaritySourceStamp left,
        SimilaritySourceStamp right,CancellationToken token=default)
        =>CheckSimilarityPairCatalogAsync(left,right,true,token);

    private async Task<bool> CheckSimilarityPairCatalogAsync(SimilaritySourceStamp left,
        SimilaritySourceStamp right,bool allowMissingIdentity,CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        token.ThrowIfCancellationRequested();
        if(left.AssetId==right.AssetId||left.LibraryId!=right.LibraryId||
            !string.Equals(left.CatalogIdentity,right.CatalogIdentity,StringComparison.Ordinal)||
            !(allowMissingIdentity&&left.Identity is null||IsCanonicalFastSimilarityIdentity(left.Identity))||
            !(allowMissingIdentity&&right.Identity is null||IsCanonicalFastSimilarityIdentity(right.Identity)))
            return false;
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction(deferred:true);
        var a=await ReadSimilaritySourceAsync(c,tx,left.LibraryId,left.AssetId,token).ConfigureAwait(false);
        var b=await ReadSimilaritySourceAsync(c,tx,right.LibraryId,right.AssetId,token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        bool current=a==left&&b==right;
        tx.Commit();
        return current;
    }

    private static bool IsCanonicalFastSimilarityIdentity(string? identity) =>
        identity is not null && FileSourceIdentityProbe.IsValid(identity) &&
        FileSourceIdentityProbe.GetKind(identity)!=FileSourceIdentityKind.Sha256 &&
        string.Equals(identity,FileSourceIdentityProbe.Normalize(identity),StringComparison.Ordinal);

    // A caller may supply newly discovered technical metadata only after
    // obtaining the actual fast identity under a held source guard. Commit
    // both records atomically or neither. No filesystem access here.
    public async Task<bool> StoreSimilaritySignatureAsync(SimilaritySourceStamp stamp,
        SimilaritySignatureStatus status,SimilarityFingerprint? fingerprint,AssetTechnicalMetadata? discoveredTechnical=null,
        SimilarityBackgroundSignature? background=null, CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(stamp);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stamp.LibraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stamp.AssetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(stamp.Revision);
        ArgumentOutOfRangeException.ThrowIfNegative(stamp.Size);
        ArgumentException.ThrowIfNullOrWhiteSpace(stamp.RelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(stamp.RootPath);
        _=ValidateSavedSearchCatalogIdentity(stamp.CatalogIdentity);
        if(!IsCanonicalFastSimilarityIdentity(stamp.Identity))
            throw new ArgumentException("A verified canonical fast identity is required.",nameof(stamp));
        if(status is not (SimilaritySignatureStatus.Ready or SimilaritySignatureStatus.Unsupported or SimilaritySignatureStatus.Invalid) ||
            (status==SimilaritySignatureStatus.Ready)!=fingerprint.HasValue)
            throw new ArgumentException("Signature status and payload disagree.",nameof(status));
        if(discoveredTechnical is { } technical &&
            (status!=SimilaritySignatureStatus.Ready || technical.Width<=0 || technical.Height<=0 ||
             technical.RawWidth<=0 || technical.RawHeight<=0 || string.IsNullOrWhiteSpace(technical.Format) ||
             technical.Format.Length>64 || !string.Equals(technical.SourceIdentity,stamp.Identity,StringComparison.Ordinal)))
            throw new ArgumentException("Discovered technical evidence must match the verified ready source.",nameof(discoveredTechnical));
        if(background is not null && (status!=SimilaritySignatureStatus.Ready ||
            background.Status is not (SimilarityBackgroundStatus.Opaque or SimilarityBackgroundStatus.Transparent) ||
            (background.Status==SimilarityBackgroundStatus.Transparent)!=background.Fingerprint.HasValue))
            throw new ArgumentException("Background signature status and payload disagree.",nameof(background));
        byte[]? backgroundPayload=background?.Fingerprint is { } alternate
            ? SimilarityDescriptorContract.Encode(alternate):null;
        byte[]? payload=fingerprint is { } h?SimilarityDescriptorContract.Encode(h):null;
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction();
        if(discoveredTechnical is { } discovered)
        {
            // Reserve the same transaction before checking the catalog, root,
            // revision and identity. Existing generation-only evidence may
            // conflict (including a different identity scheme); do not
            // overwrite it or invent a new source revision in this operation.
            await using var preflight=c.CreateCommand();
            preflight.Transaction=tx;
            preflight.CommandText="""
                SELECT EXISTS(
                    SELECT 1 FROM assets a JOIN libraries l ON l.id=a.library_id AND l.is_enabled=1
                    WHERE a.library_id=$library AND a.id=$asset AND a.source_revision=$revision
                      AND a.file_size=$size AND a.modified_at_utc_ticks=$modified
                      AND a.relative_path=$path COLLATE BINARY AND l.root_path=$root COLLATE BINARY
                      AND EXISTS(SELECT 1 FROM saved_search_catalog_identity WHERE singleton=1 AND identity=$catalog)
                      AND NOT EXISTS(SELECT 1 FROM asset_technical_metadata t
                          WHERE t.asset_id=a.id AND t.source_revision=a.source_revision)
                      AND NOT EXISTS(SELECT 1 FROM asset_generation_metadata g
                          WHERE g.asset_id=a.id AND g.source_revision=a.source_revision
                            AND g.source_size=a.file_size AND g.source_modified_utc_ticks=a.modified_at_utc_ticks
                            AND (g.source_identity IS NULL OR g.source_identity<>$identity COLLATE BINARY))
                );
                """;
            preflight.Parameters.AddWithValue("$library",stamp.LibraryId);
            preflight.Parameters.AddWithValue("$asset",stamp.AssetId);
            preflight.Parameters.AddWithValue("$revision",stamp.Revision);
            preflight.Parameters.AddWithValue("$size",stamp.Size);
            preflight.Parameters.AddWithValue("$modified",stamp.ModifiedUtcTicks);
            preflight.Parameters.AddWithValue("$path",stamp.RelativePath);
            preflight.Parameters.AddWithValue("$root",stamp.RootPath);
            preflight.Parameters.AddWithValue("$catalog",stamp.CatalogIdentity);
            preflight.Parameters.AddWithValue("$identity",stamp.Identity!);
            if(Convert.ToInt64(await preflight.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture)!=1)
            {tx.Rollback();return false;}
            bool established=await UpdateTechnicalMetadataOnConnectionAsync(c,stamp.LibraryId,stamp.AssetId,
                stamp.Revision,stamp.Size,stamp.ModifiedUtcTicks,discovered,stamp.Identity!,
                DateTimeOffset.UtcNow.UtcDateTime.Ticks,cancellationToken: token,timingObserver: null,connectionOpenTicks: 0L,batchTransaction:tx).ConfigureAwait(false);
            if(!established){tx.Rollback();return false;}
        }
        await using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO asset_similarity_signature(asset_id,source_revision,source_size,
                source_modified_utc_ticks,source_identity,descriptor_version,status,fingerprint)
            SELECT a.id,a.source_revision,a.file_size,a.modified_at_utc_ticks,t.source_identity,$version,$status,$fingerprint
            FROM assets a JOIN libraries l ON l.id=a.library_id AND l.is_enabled=1
            JOIN asset_technical_metadata t ON t.asset_id=a.id AND t.source_revision=a.source_revision
            WHERE a.library_id=$library AND a.id=$asset AND a.source_revision=$revision
              AND a.file_size=$size AND a.modified_at_utc_ticks=$modified
              AND a.relative_path=$path COLLATE BINARY AND l.root_path=$root COLLATE BINARY
              AND t.source_identity=$identity COLLATE BINARY
              AND EXISTS(SELECT 1 FROM saved_search_catalog_identity WHERE singleton=1 AND identity=$catalog)
            ON CONFLICT(asset_id) DO UPDATE SET
                source_revision=excluded.source_revision,source_size=excluded.source_size,
                source_modified_utc_ticks=excluded.source_modified_utc_ticks,source_identity=excluded.source_identity,
                descriptor_version=excluded.descriptor_version,status=excluded.status,fingerprint=excluded.fingerprint
            WHERE asset_similarity_signature.source_revision<=excluded.source_revision
              AND asset_similarity_signature.descriptor_version<=excluded.descriptor_version;
            """;
        cmd.Parameters.AddWithValue("$library",stamp.LibraryId);
        cmd.Parameters.AddWithValue("$asset",stamp.AssetId);
        cmd.Parameters.AddWithValue("$revision",stamp.Revision);
        cmd.Parameters.AddWithValue("$size",stamp.Size);
        cmd.Parameters.AddWithValue("$modified",stamp.ModifiedUtcTicks);
        cmd.Parameters.AddWithValue("$path",stamp.RelativePath);
        cmd.Parameters.AddWithValue("$root",stamp.RootPath);
        cmd.Parameters.AddWithValue("$identity",stamp.Identity!);
        cmd.Parameters.AddWithValue("$catalog",stamp.CatalogIdentity);
        cmd.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
        cmd.Parameters.AddWithValue("$status",(int)status);
        cmd.Parameters.Add("$fingerprint",SqliteType.Blob).Value=(object?)payload??DBNull.Value;
        int written=await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if(written!=1){tx.Rollback();return false;}
        if(background is not null && !await StoreBackgroundSignatureOnConnectionAsync(c,tx,stamp,background,
            backgroundPayload,token).ConfigureAwait(false))
        {tx.Rollback();return false;}
        token.ThrowIfCancellationRequested();
        tx.Commit();return true;
    }

    public async Task<SimilarityCatalogSnapshot> LoadSimilaritySnapshotAsync(long libraryId,
        CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction(deferred:true);
        string catalog=await ReadSavedSearchCatalogIdentityAsync(c,tx,token).ConfigureAwait(false);
        long total,ready,unsupported,invalid;
        await using(var counts=c.CreateCommand())
        {
            counts.Transaction=tx;
            counts.CommandText="""
                SELECT (SELECT count(*) FROM assets WHERE library_id=$library),
                       EXISTS(SELECT 1 FROM libraries WHERE id=$library AND is_enabled=1),
                       count(CASE WHEN s.status=1 THEN 1 END),
                       count(CASE WHEN s.status=2 THEN 1 END),
                       count(CASE WHEN s.status=3 THEN 1 END)
                """+" "+SimilarityEligibleJoin+" "+SimilarityCurrentRowsWhere;
            counts.Parameters.AddWithValue("$library",libraryId);
            counts.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
            await using var rd=await counts.ExecuteReaderAsync(token).ConfigureAwait(false);
            if(!await rd.ReadAsync(token).ConfigureAwait(false)||rd.GetInt64(1)!=1)
                throw new InvalidOperationException("Library is unavailable or disabled.");
            total=rd.GetInt64(0);ready=rd.GetInt64(2);unsupported=rd.GetInt64(3);invalid=rd.GetInt64(4);
        }
        if(ready>SimilarityCandidateSearch.MaxRows)
            throw new InvalidOperationException("Explicit ready-row session budget exceeded; no partial result is returned.");
        var rows=new SimilarityCandidateRow[checked((int)ready)];
        await using(var cmd=c.CreateCommand())
        {
            cmd.Transaction=tx;
            // Small libraries may be sparse among many unrelated asset IDs.
            // Walk the existing scope index and sort at most the scoped count,
            // once, instead of touching unrelated asset rows. Keep the larger
            // snapshot on bounded pages, where a repeated scope sort is costly.
            const int MaxOneSortScope=16_384;
            bool paged=total>MaxOneSortScope;
            string assetScan=paged?"assets a NOT INDEXED":"assets a INDEXED BY idx_assets_library_folder";
            cmd.CommandText="SELECT a.id,a.source_revision,"+SimilarityPrimaryBlobProjection+" FROM "+assetScan+" "+"""
                CROSS JOIN asset_technical_metadata t ON t.asset_id=a.id
                CROSS JOIN asset_similarity_signature s ON s.asset_id=a.id
                """+" "+SimilarityCurrentRowsWhere+" AND s.status=1"+
                (paged?" AND a.id>$after ORDER BY a.id LIMIT $limit":" ORDER BY a.id");
            cmd.Parameters.AddWithValue("$library",libraryId);
            cmd.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
            cmd.Parameters.AddWithValue("$fingerprintBytes",SimilarityDescriptorContract.FingerprintBytes);
            if(paged)
            {
                cmd.Parameters.AddWithValue("$after",0L);
                cmd.Parameters.AddWithValue("$limit",SimilarityPageSize);
            }
            long after=0;int loaded=0;
            while(true)
            {
                token.ThrowIfCancellationRequested();
                if(paged)cmd.Parameters["$after"].Value=after;
                int page=0;
                await using(var rd=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while(await rd.ReadAsync(token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();
                        long id=rd.GetInt64(0),revision=rd.GetInt64(1);
                        if(id<=after||revision<=0||loaded>=rows.Length)
                            throw new InvalidDataException("Similarity snapshot row invariant failed.");
                        if(rd.GetValue(2) is not byte[] payload)
                            throw new InvalidDataException("Similarity snapshot blob type or length mismatch.");
                        rows[loaded++]=new(id,revision,SimilarityDescriptorContract.Decode(payload));
                        after=id;page++;
                    }
                }
                if(!paged||page<SimilarityPageSize)break;
            }
            if(loaded!=rows.Length)throw new InvalidDataException("Similarity snapshot count mismatch.");
        }
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(catalog,libraryId,total,unsupported,invalid,rows);
    }
}
