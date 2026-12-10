namespace Lumine.Library;

public sealed record SimilarityCandidateLabel(long AssetId,long Revision,string RelativePath);

public sealed partial class LibraryRepository
{
    // Bounded display lookup only. No path access, source IO, or thumbnail
    // decode. Caller must compare revisions against displayed results.
    public async Task<IReadOnlyList<SimilarityCandidateLabel>> GetSimilarityCandidateLabelsAsync(
        string catalogIdentity,long libraryId,IReadOnlyList<long> assetIds,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        if(assetIds.Count>256||assetIds.Any(x=>x<=0)||assetIds.Distinct().Count()!=assetIds.Count)
            throw new ArgumentOutOfRangeException(nameof(assetIds));
        token.ThrowIfCancellationRequested();
        if(assetIds.Count==0)return Array.Empty<SimilarityCandidateLabel>();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=c.BeginTransaction(deferred:true);
        if(await ReadSavedSearchCatalogIdentityAsync(c,tx,token).ConfigureAwait(false)!=catalogIdentity)
            return Array.Empty<SimilarityCandidateLabel>();
        await using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        var names=new string[assetIds.Count];
        for(int i=0;i<names.Length;i++)
        {
            names[i]="$id"+i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            cmd.Parameters.AddWithValue(names[i],assetIds[i]);
        }
        cmd.Parameters.AddWithValue("$library",libraryId);
        cmd.CommandText="SELECT a.id,a.source_revision,a.relative_path FROM assets a "+
            "JOIN libraries l ON l.id=a.library_id AND l.is_enabled=1 "+
            "WHERE a.library_id=$library AND a.id IN ("+string.Join(",",names)+")";
        var rows=new List<SimilarityCandidateLabel>(assetIds.Count);
        await using(var reader=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
            while(await reader.ReadAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                rows.Add(new(reader.GetInt64(0),reader.GetInt64(1),reader.GetString(2)));
            }
        tx.Commit();
        return rows.AsReadOnly();
    }
}
