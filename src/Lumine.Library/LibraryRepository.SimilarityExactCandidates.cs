using Microsoft.Data.Sqlite;

namespace Lumine.Library;

// Size equality is a necessary condition for encoded byte equality, NOT
// evidence of image similarity or proof of duplicate content. Include
// unprobed/unsupported images: neither decoding nor hashes are prerequisites.
public sealed record SimilarityExactSizeCandidate(long AssetId,long SourceRevision);

public sealed record SimilarityExactSizePage(
    string CatalogIdentity,long LibraryId,long SourceAssetId,long SourceRevision,
    long FileSize,long TotalCandidates,long AfterAssetId,
    IReadOnlyList<SimilarityExactSizeCandidate> Candidates,bool HasMore)
{
    public long? NextAfterAssetId => HasMore&&Candidates.Count!=0?Candidates[^1].AssetId:null;
}

// Each call is one short historical catalog observation. Continuation is
// keyset-based, not a durable snapshot across UI requests. A changed source
// or catalog invalidates the request; other asset changes require refresh.
public sealed partial class LibraryRepository
{
    public const int MaxExactSizePage=256;

    public async Task<SimilarityExactSizePage?> GetExactSizeCandidatesAsync(
        string catalogIdentity,long libraryId,long sourceAssetId,long sourceRevision,
        int limit=64,long afterAssetId=0,CancellationToken token=default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogIdentity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(libraryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceAssetId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceRevision);
        ArgumentOutOfRangeException.ThrowIfNegative(afterAssetId);
        if(limit is <1 or >MaxExactSizePage)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction(deferred:true);
        string currentCatalog=await ReadSavedSearchCatalogIdentityAsync(c,tx,token).ConfigureAwait(false);
        if(!string.Equals(catalogIdentity,currentCatalog,StringComparison.Ordinal))
            return null;
        long size;
        await using(var source=c.CreateCommand())
        {
            source.Transaction=tx;
            source.CommandText="""
                SELECT a.file_size FROM assets a
                JOIN libraries l ON l.id=a.library_id AND l.is_enabled=1
                WHERE a.library_id=$library AND a.id=$source AND a.source_revision=$revision
                """;
            source.Parameters.AddWithValue("$library",libraryId);
            source.Parameters.AddWithValue("$source",sourceAssetId);
            source.Parameters.AddWithValue("$revision",sourceRevision);
            object? value=await source.ExecuteScalarAsync(token).ConfigureAwait(false);
            if(value is not long bytes)return null;
            size=bytes;
        }
        // Deliberately use existing catalog indexes. Do not impose a new
        // ingestion-wide index until actual query/foreground costs measured.
        const string filter=" FROM assets WHERE library_id=$library AND file_size=$size AND id<>$source";
        void Bind(SqliteCommand cmd)
        {
            cmd.Transaction=tx;
            cmd.Parameters.AddWithValue("$library",libraryId);
            cmd.Parameters.AddWithValue("$size",size);
            cmd.Parameters.AddWithValue("$source",sourceAssetId);
        }
        long total;
        await using(var count=c.CreateCommand())
        {
            Bind(count);
            count.CommandText="SELECT count(*)"+filter;
            total=Convert.ToInt64(await count.ExecuteScalarAsync(token).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }
        var rows=new List<SimilarityExactSizeCandidate>(limit+1);
        await using(var page=c.CreateCommand())
        {
            Bind(page);
            page.CommandText="SELECT id,source_revision"+filter+" AND id>$after ORDER BY id LIMIT $limit";
            page.Parameters.AddWithValue("$after",afterAssetId);
            page.Parameters.AddWithValue("$limit",limit+1);
            await using var reader=await page.ExecuteReaderAsync(token).ConfigureAwait(false);
            long previous=afterAssetId;
            while(await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                long id=reader.GetInt64(0),revision=reader.GetInt64(1);
                if(id<=previous||revision<=0||rows.Count>=limit+1)
                    throw new InvalidDataException("Exact-size candidate page invariant failed.");
                rows.Add(new(id,revision));previous=id;
            }
        }
        bool more=rows.Count>limit;
        if(more)rows.RemoveAt(rows.Count-1);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(currentCatalog,libraryId,sourceAssetId,sourceRevision,size,total,afterAssetId,
            rows.AsReadOnly(),more);
    }
}
