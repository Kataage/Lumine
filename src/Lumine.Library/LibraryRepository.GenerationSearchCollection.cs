using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public readonly record struct GenerationSearchCollectionPage(
    long NextAfterId,bool Completed,int Visited,int Deleted);

public sealed partial class LibraryRepository
{
    public const int MaxGenerationSearchCollectionPageSize=128;

    public async Task<long> GetGenerationSearchTermHorizonAsync(CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=c.CreateCommand();
        cmd.CommandText="SELECT COALESCE(MAX(id),0) FROM generation_search_term;";
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token).ConfigureAwait(false),CultureInfo.InvariantCulture);
    }

    // One small write transaction, indexed reference check, no reference counts
    // or cached term IDs. A later sweep catches newly orphaned/reused lower IDs.
    // No VACUUM or forced checkpoint; freed pages are reusable by SQLite.
    public async Task<GenerationSearchCollectionPage> CollectGenerationSearchTermsAsync(
        long afterId,long throughId,int limit=MaxGenerationSearchCollectionPageSize,
        CancellationToken token=default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughId,afterId);
        if(limit is <1 or >MaxGenerationSearchCollectionPageSize)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if(afterId==throughId)return new(throughId,true,0,0);
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        using var tx=c.BeginTransaction();
        var ids=new List<long>(limit);
        using(var page=c.CreateCommand())
        {
            page.Transaction=tx;
            page.CommandText="SELECT id FROM generation_search_term WHERE id>$after AND id<=$through ORDER BY id LIMIT $limit;";
            page.Parameters.AddWithValue("$after",afterId);page.Parameters.AddWithValue("$through",throughId);
            page.Parameters.AddWithValue("$limit",limit);
            using var reader=page.ExecuteReader();
            while(reader.Read()){token.ThrowIfCancellationRequested();ids.Add(reader.GetInt64(0));}
        }
        int deleted=0;
        using(var remove=c.CreateCommand())
        {
            remove.Transaction=tx;
            remove.CommandText="DELETE FROM generation_search_term WHERE id=$id AND NOT EXISTS(SELECT 1 FROM generation_search_value WHERE term_id=$id);";
            var id=remove.Parameters.Add("$id",SqliteType.Integer);
            foreach(long candidate in ids)
            {
                token.ThrowIfCancellationRequested();id.Value=candidate;deleted+=remove.ExecuteNonQuery();
            }
        }
        token.ThrowIfCancellationRequested();tx.Commit();
        bool complete=ids.Count<limit||ids[^1]==throughId;
        return new(complete?throughId:ids[^1],complete,ids.Count,deleted);
    }
}
