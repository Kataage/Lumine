namespace Lumine.Library;

// Bounded explicit work list, not a held DB transaction or a guarantee
// that the listed source remains unchanged until analysis.
public sealed record SimilarityPendingAsset(long AssetId,long Revision);
public sealed record SimilarityPendingPage(string CatalogIdentity,long LibraryId,string RootPath,
    IReadOnlyList<SimilarityPendingAsset> Assets,bool HasMore);

public sealed partial class LibraryRepository
{
    public const int MaxSimilarityAnalysisBatch=16;

    // Current eligible signature rows (all recorded statuses) are excluded.
    // Unknown, stale and previous-version rows are candidates. No decode,
    // implicit scan at startup, or unbounded in-memory queue.
    public async Task<SimilarityPendingPage?> GetSimilarityPendingPageAsync(string catalogIdentity,long libraryId,
        string expectedRoot,long afterAssetId=0,int limit=MaxSimilarityAnalysisBatch,CancellationToken token=default,
        bool includeBackgroundFingerprint=false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegative(afterAssetId);
        if(limit is <1 or >MaxSimilarityAnalysisBatch)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction(deferred:true);
        if(await ReadSavedSearchCatalogIdentityAsync(c,tx,token).ConfigureAwait(false)!=catalogIdentity)return null;
        await using(var scope=c.CreateCommand())
        {
            scope.Transaction=tx;
            scope.CommandText="SELECT root_path FROM libraries WHERE id=$library AND is_enabled=1";
            scope.Parameters.AddWithValue("$library",libraryId);
            if(await scope.ExecuteScalarAsync(token).ConfigureAwait(false) is not string root||
                !string.Equals(root,expectedRoot,StringComparison.Ordinal))return null;
        }
        await using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        // assets.id aliases SQLite rowid. Force the ordered keyset seek:
        // on fresh catalogs the planner can otherwise scan and sort the
        // entire library by folder for every one-image slice. This does
        // not add a startup index build; sparse libraries can still scan
        // intervening rows in other libraries, which the scope filter excludes.
        cmd.CommandText="""
            SELECT a.id,a.source_revision FROM assets a NOT INDEXED
            WHERE a.library_id=$library AND a.id>$after
              AND NOT EXISTS(
                SELECT 1 FROM asset_similarity_signature s
                JOIN asset_technical_metadata t ON t.asset_id=a.id AND t.source_revision=a.source_revision
                WHERE s.asset_id=a.id AND s.source_revision=a.source_revision
                  AND s.source_size=a.file_size AND s.source_modified_utc_ticks=a.modified_at_utc_ticks
                  AND s.source_identity=t.source_identity AND s.descriptor_version=$version
            """+" "+(includeBackgroundFingerprint
                ?"""
                  AND (s.status<>1 OR EXISTS(
                    SELECT 1 FROM asset_similarity_background_signature b
                    WHERE b.asset_id=s.asset_id AND b.source_revision=s.source_revision
                      AND b.source_size=s.source_size AND b.source_modified_utc_ticks=s.source_modified_utc_ticks
                      AND b.source_identity=s.source_identity COLLATE BINARY
                      AND b.primary_descriptor_version=s.descriptor_version AND b.primary_fingerprint=s.fingerprint
                      AND b.background_descriptor_version=$backgroundVersion
                  ))
                  """
                : "")+" "+"""
              )
            ORDER BY a.id LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$library",libraryId);
        cmd.Parameters.AddWithValue("$after",afterAssetId);
        cmd.Parameters.AddWithValue("$version",SimilarityDescriptorContract.Version);
        if(includeBackgroundFingerprint)cmd.Parameters.AddWithValue("$backgroundVersion",SimilarityBackgroundDescriptorContract.Version);
        cmd.Parameters.AddWithValue("$limit",limit+1);
        var rows=new List<SimilarityPendingAsset>(limit+1);
        long previous=afterAssetId;
        await using(var rd=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            while(await rd.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                long id=rd.GetInt64(0),revision=rd.GetInt64(1);
                if(id<=previous||revision<=0||rows.Count>=limit+1)
                    throw new InvalidDataException("Pending similarity page invariant failed.");
                rows.Add(new(id,revision));previous=id;
            }
        }
        bool more=rows.Count>limit;
        if(more)rows.RemoveAt(rows.Count-1);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(catalogIdentity,libraryId,expectedRoot,rows.AsReadOnly(),more);
    }
}
