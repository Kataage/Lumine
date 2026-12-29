using System.Buffers.Binary;
using System.Security.Cryptography;
using Lumine.Core.Similarity;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

// Separate versioned evidence. No row means not analyzed for this feature;
// opaque is an explicit verified absence of a transparent-background variant.
public enum SimilarityBackgroundStatus { Opaque=1, Transparent=2 }
public sealed record SimilarityBackgroundSignature(SimilarityBackgroundStatus Status,SimilarityFingerprint? Fingerprint);
public static class SimilarityBackgroundDescriptorContract { public const int Version=1; }
public sealed record SimilarityBackgroundSnapshotEvidence(string CatalogIdentity,long LibraryId,
    int PrimaryVersion,int BackgroundVersion,long PrimaryReady,long Analyzed,long Transparent,string RowsSha256);
internal readonly record struct SimilarityBackgroundRow(long AssetId,long Revision,SimilarityFingerprint Primary,
    SimilarityFingerprint? Alternate);

// Read-only, explicitly scoped detached snapshot; no mixing primary ranks.
// Eligibility depends on matching the current primary signature bytes and stamp.
public sealed class SimilarityBackgroundSnapshot
{
    private readonly SimilarityBackgroundRow[] _rows;
    private readonly long _transparent;
    internal SimilarityBackgroundSnapshot(string catalog,long library,long ready,SimilarityBackgroundRow[] rows)
    {
        CatalogIdentity=catalog;LibraryId=library;PrimaryReady=ready;_rows=rows;
        _transparent=rows.LongCount(x=>x.Alternate.HasValue);
    }
    public string CatalogIdentity { get; }
    public long LibraryId { get; }
    public long PrimaryReady { get; }
    public long Analyzed=>_rows.LongLength;
    public long Unknown=>PrimaryReady-Analyzed;
    public long Transparent=>_transparent;
    public long Opaque=>Analyzed-Transparent;
    public bool ContainsReadyRevision(long assetId,long revision)
    {
        int lo=0,hi=_rows.Length-1;
        while(lo<=hi)
        {
            int m=lo+(hi-lo)/2;
            if(_rows[m].AssetId==assetId)return _rows[m].Revision==revision;
            if(_rows[m].AssetId<assetId)lo=m+1;else hi=m-1;
        }
        return false;
    }
    public SimilarityBackgroundSnapshotEvidence GetEvidence(CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        using var digest=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        // Feed the same canonical bytes in bounded blocks, avoiding a native
        // hash call for every small row. The final partial block is exact-sized.
        const int RowBytes=113, RowsPerBlock=64;
        Span<byte> block=stackalloc byte[RowBytes*RowsPerBlock];
        int buffered=0;
        static void Write(Span<byte> b,SimilarityFingerprint h)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(b[..8],h.D64);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(8,8),h.P63);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(16,8),h.P255A);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(24,8),h.P255B);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(32,8),h.P255C);
            BinaryPrimitives.WriteUInt64LittleEndian(b.Slice(40,8),h.P255D);
        }
        for(int i=0;i<_rows.Length;i++)
        {
            if((i&1023)==0)token.ThrowIfCancellationRequested();
            Span<byte> row=block.Slice(buffered*RowBytes,RowBytes);
            var item=_rows[i];
            BinaryPrimitives.WriteInt64LittleEndian(row[..8],item.AssetId);
            BinaryPrimitives.WriteInt64LittleEndian(row.Slice(8,8),item.Revision);
            row[16]=(byte)(item.Alternate.HasValue?2:1);
            Write(row.Slice(17,48),item.Primary);
            if(item.Alternate is { } alt)Write(row.Slice(65,48),alt);else row.Slice(65,48).Clear();
            if(++buffered==RowsPerBlock){digest.AppendData(block);buffered=0;}
        }
        token.ThrowIfCancellationRequested();
        if(buffered!=0)digest.AppendData(block[..(buffered*RowBytes)]);
        token.ThrowIfCancellationRequested();
        return new(CatalogIdentity,LibraryId,SimilarityDescriptorContract.Version,SimilarityBackgroundDescriptorContract.Version,
            PrimaryReady,Analyzed,Transparent,Convert.ToHexString(digest.GetHashAndReset()));
    }
    public SimilarityCandidateResult Search(long assetId,long revision,SimilarityQueryPolicy policy,CancellationToken token=default)=>
        Search(assetId,revision,policy,null,token);

    public SimilarityCandidateResult Search(long assetId,long revision,SimilarityQueryPolicy policy,
        SimilarityCandidate? after,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(assetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        if(policy.Limit is <1 or >SimilarityCandidateSearch.MaxResults ||
            policy.D64Radius is <0 or >64 || policy.P63Radius is <0 or >63 || policy.P255Radius is <0 or >255 ||
            (policy.D64Radius is null&&policy.P63Radius is null&&policy.P255Radius is null))
            throw new ArgumentOutOfRangeException(nameof(policy));
        int lo=0,hi=_rows.Length-1;SimilarityBackgroundRow? query=null;
        while(lo<=hi)
        {
            int m=lo+(hi-lo)/2;var row=_rows[m];
            if(row.AssetId==assetId){if(row.Revision==revision)query=row;break;}
            if(row.AssetId<assetId)lo=m+1;else hi=m-1;
        }
        if(query is not { } q)throw new InvalidOperationException("Source background evidence is unavailable or stale.");
        bool transparent=q.Alternate.HasValue;
        var opposite=new SimilarityCandidateRow[checked((int)(transparent?Opaque:Transparent))];
        int loaded=0;
        for(int i=0;i<_rows.Length;i++)
        {
            if((i&1023)==0)token.ThrowIfCancellationRequested();
            var row=_rows[i];
            if(row.AssetId==assetId||row.Alternate.HasValue==transparent)continue;
            // Exclude every current primary-policy match, including results
            // beyond top K; the separate shelf must not reorder primary ranks.
            var d=SimilarityCandidateSearch.Distances(q.Primary,row.Primary);
            if((policy.D64Radius is int rd&&d.D64<=rd)||(policy.P63Radius is int rp&&d.P63<=rp)||
                (policy.P255Radius is int rq&&d.P255<=rq))continue;
            opposite[loaded++]=new(row.AssetId,row.Revision,transparent?row.Primary:row.Alternate!.Value);
        }
        return SimilarityCandidateSearch.Search(opposite.AsSpan(0,loaded),assetId,q.Alternate??q.Primary,policy,after,token);
    }
}

public sealed partial class LibraryRepository
{
    private static async Task<bool> StoreBackgroundSignatureOnConnectionAsync(SqliteConnection c,SqliteTransaction tx,
        SimilaritySourceStamp stamp,SimilarityBackgroundSignature background,byte[]? payload,CancellationToken token)
    {
        await using var cmd=c.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO asset_similarity_background_signature(asset_id,source_revision,source_size,
                source_modified_utc_ticks,source_identity,primary_descriptor_version,background_descriptor_version,
                primary_fingerprint,status,fingerprint)
            SELECT s.asset_id,s.source_revision,s.source_size,s.source_modified_utc_ticks,s.source_identity,
                s.descriptor_version,$backgroundVersion,s.fingerprint,$status,$fingerprint
            FROM asset_similarity_signature s
            WHERE s.asset_id=$asset AND s.source_revision=$revision AND s.source_size=$size
              AND s.source_modified_utc_ticks=$modified AND s.source_identity=$identity COLLATE BINARY
              AND s.descriptor_version=$version AND s.status=1
            ON CONFLICT(asset_id) DO UPDATE SET
                source_revision=excluded.source_revision,source_size=excluded.source_size,
                source_modified_utc_ticks=excluded.source_modified_utc_ticks,source_identity=excluded.source_identity,
                primary_descriptor_version=excluded.primary_descriptor_version,
                background_descriptor_version=excluded.background_descriptor_version,
                primary_fingerprint=excluded.primary_fingerprint,status=excluded.status,fingerprint=excluded.fingerprint
            WHERE asset_similarity_background_signature.source_revision<=excluded.source_revision
              AND asset_similarity_background_signature.primary_descriptor_version<=excluded.primary_descriptor_version
              AND asset_similarity_background_signature.background_descriptor_version<=excluded.background_descriptor_version;
            """;
        cmd.Parameters.AddWithValue("$asset",stamp.AssetId);
        cmd.Parameters.AddWithValue("$revision",stamp.Revision);
        cmd.Parameters.AddWithValue("$size",stamp.Size);
        cmd.Parameters.AddWithValue("$modified",stamp.ModifiedUtcTicks);
        cmd.Parameters.AddWithValue("$identity",stamp.Identity!);
        cmd.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
        cmd.Parameters.AddWithValue("$backgroundVersion",SimilarityBackgroundDescriptorContract.Version);
        cmd.Parameters.AddWithValue("$status",(int)background.Status);
        cmd.Parameters.Add("$fingerprint",SqliteType.Blob).Value=(object?)payload??DBNull.Value;
        return await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false)==1;
    }

    private const string BackgroundCurrentRowsWhere="""
        AND b.source_revision=a.source_revision
        AND b.source_size=a.file_size
        AND b.source_modified_utc_ticks=a.modified_at_utc_ticks
        AND b.source_identity=t.source_identity COLLATE BINARY
        AND b.primary_descriptor_version=s.descriptor_version
        AND b.primary_fingerprint=s.fingerprint
        AND b.background_descriptor_version=$backgroundVersion
        """;

    // Keep a genuine NULL (opaque) distinct from a malformed non-null
    // alternate. The integer sentinel is rejected below without fetching
    // an oversized or wrongly typed managed payload.
    private const string SimilarityAlternateBlobProjection="""
        CASE WHEN b.fingerprint IS NULL THEN NULL
             WHEN typeof(b.fingerprint)='blob'
             THEN CASE WHEN length(b.fingerprint)=$fingerprintBytes THEN b.fingerprint ELSE 0 END
             ELSE 0
        END
        """;

    public async Task<SimilarityBackgroundSnapshot> LoadSimilarityBackgroundSnapshotAsync(long libraryId,CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction(deferred:true);
        string catalog=await ReadSavedSearchCatalogIdentityAsync(c,tx,token).ConfigureAwait(false);
        long total,ready,analyzed;
        await using(var counts=c.CreateCommand())
        {
            counts.Transaction=tx;
            // Aggregate in SQLite: null-extended eligible sidecar rows count
            // toward primary readiness but not analyzed background coverage.
            // No unprepared primary fingerprints cross the managed boundary.
            counts.CommandText="""
                SELECT (SELECT count(*) FROM assets WHERE library_id=$library),
                       EXISTS(SELECT 1 FROM libraries WHERE id=$library AND is_enabled=1),
                       count(*),count(b.asset_id)
                """+" "+SimilarityEligibleJoin+" "+
                "LEFT JOIN asset_similarity_background_signature b ON b.asset_id=a.id "+
                BackgroundCurrentRowsWhere+" "+SimilarityCurrentRowsWhere+" AND s.status=1";
            counts.Parameters.AddWithValue("$library",libraryId);
            counts.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
            counts.Parameters.AddWithValue("$backgroundVersion",SimilarityBackgroundDescriptorContract.Version);
            await using var rd=await counts.ExecuteReaderAsync(token).ConfigureAwait(false);
            if(!await rd.ReadAsync(token).ConfigureAwait(false)||rd.GetInt64(1)!=1)
                throw new InvalidOperationException("Library is unavailable or disabled.");
            total=rd.GetInt64(0);ready=rd.GetInt64(2);analyzed=rd.GetInt64(3);
        }
        if(ready>SimilarityCandidateSearch.MaxRows)
            throw new InvalidOperationException("Explicit ready-row session budget exceeded; no partial result is returned.");
        if(analyzed<0||analyzed>ready)throw new InvalidDataException("Background coverage invariant failed.");
        if(analyzed==0)
        {
            token.ThrowIfCancellationRequested();tx.Commit();
            return new(catalog,libraryId,ready,[]);
        }
        const int MaxOneSortScope=16_384;
        bool paged=total>MaxOneSortScope;
        string scan=paged?"assets a NOT INDEXED":"assets a INDEXED BY idx_assets_library_folder";
        string from=" FROM "+scan+" "+"""
            CROSS JOIN asset_technical_metadata t ON t.asset_id=a.id
            CROSS JOIN asset_similarity_signature s ON s.asset_id=a.id
            CROSS JOIN asset_similarity_background_signature b ON b.asset_id=a.id
            """+" "+SimilarityCurrentRowsWhere+" AND s.status=1 "+BackgroundCurrentRowsWhere;
        void Bind(SqliteCommand cmd)
        {
            cmd.Transaction=tx;cmd.Parameters.AddWithValue("$library",libraryId);
            cmd.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
            cmd.Parameters.AddWithValue("$backgroundVersion",SimilarityBackgroundDescriptorContract.Version);
        }
        var rows=new SimilarityBackgroundRow[checked((int)analyzed)];
        await using(var cmd=c.CreateCommand())
        {
            Bind(cmd);cmd.CommandText="SELECT a.id,a.source_revision,"+SimilarityPrimaryBlobProjection+
                ",b.status,"+SimilarityAlternateBlobProjection+from+
                (paged?" AND a.id>$after ORDER BY a.id LIMIT $limit":" ORDER BY a.id");
            cmd.Parameters.AddWithValue("$fingerprintBytes",SimilarityDescriptorContract.FingerprintBytes);
            if(paged){cmd.Parameters.AddWithValue("$after",0L);cmd.Parameters.AddWithValue("$limit",SimilarityPageSize);}
            long after=0;int loaded=0;
            while(true)
            {
                token.ThrowIfCancellationRequested();if(paged)cmd.Parameters["$after"].Value=after;
                int page=0;
                await using(var rd=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
                {
                    while(await rd.ReadAsync(token).ConfigureAwait(false))
                    {
                        token.ThrowIfCancellationRequested();long id=rd.GetInt64(0),revision=rd.GetInt64(1);
                        if(id<=after||revision<=0||loaded>=rows.Length||rd.GetValue(2) is not byte[] primaryPayload)
                            throw new InvalidDataException("Background snapshot primary row invariant failed.");
                        var primary=SimilarityDescriptorContract.Decode(primaryPayload);
                        var status=(SimilarityBackgroundStatus)rd.GetInt32(3);
                        object alternatePayload=rd.GetValue(4);
                        SimilarityFingerprint? alternate=null;
                        if(status==SimilarityBackgroundStatus.Transparent&&alternatePayload is byte[] bytes)
                            alternate=SimilarityDescriptorContract.Decode(bytes);
                        else if(status!=SimilarityBackgroundStatus.Opaque||alternatePayload is not DBNull)
                            throw new InvalidDataException("Background snapshot payload mismatch.");
                        rows[loaded++]=new(id,revision,primary,alternate);after=id;page++;
                    }
                }
                if(!paged||page<SimilarityPageSize)break;
            }
            if(loaded!=rows.Length)throw new InvalidDataException("Background snapshot count mismatch.");
        }
        token.ThrowIfCancellationRequested();tx.Commit();
        return new(catalog,libraryId,ready,rows);
    }
}
