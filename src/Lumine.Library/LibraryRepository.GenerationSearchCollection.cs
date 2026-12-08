using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Lumine.Library;

public readonly record struct GenerationSearchCollectionPage(
    long NextAfterId,bool Completed,int Visited,int Deleted)
{
    public bool Paused { get; init; }
}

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
        CancellationToken token=default,Func<bool>? canRun=null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(afterId);
        ArgumentOutOfRangeException.ThrowIfLessThan(throughId,afterId);
        if(limit is <1 or >MaxGenerationSearchCollectionPageSize)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        if(afterId==throughId)return new(throughId,true,0,0);
        GenerationSearchCollectionPage Paused()=>new(afterId,false,0,0){Paused=true};
        bool Continue()
        {
            token.ThrowIfCancellationRequested();
            bool allowed=canRun?.Invoke()??true;
            token.ThrowIfCancellationRequested();
            return allowed;
        }
        if(!Continue())return Paused();
        await using var c=await _database.OpenConnectionAsync(token).ConfigureAwait(false);
        if(!Continue())return Paused();
        using var tx=c.BeginTransaction();
        if(!Continue())return Paused();
        var ids=new List<long>(limit);
        using(var page=c.CreateCommand())
        {
            page.Transaction=tx;
            page.CommandText="SELECT id FROM generation_search_term WHERE id>$after AND id<=$through ORDER BY id LIMIT $limit;";
            page.Parameters.AddWithValue("$after",afterId);page.Parameters.AddWithValue("$through",throughId);
            page.Parameters.AddWithValue("$limit",limit);
            using var reader=page.ExecuteReader();
            while(reader.Read())
            {
                if(!Continue())return Paused();
                ids.Add(reader.GetInt64(0));
            }
        }
        int deleted=0;
        using(var remove=c.CreateCommand())
        {
            remove.Transaction=tx;
            remove.CommandText="DELETE FROM generation_search_term WHERE id=$id AND NOT EXISTS(SELECT 1 FROM generation_search_value WHERE term_id=$id);";
            var id=remove.Parameters.Add("$id",SqliteType.Integer);
            foreach(long candidate in ids)
            {
                if(!Continue())return Paused();
                id.Value=candidate;deleted+=remove.ExecuteNonQuery();
            }
        }
        // A foreground transition rolls back the complete small page.
        // No cursor or committed deletion count is published on pause.
        if(!Continue())return Paused();
        tx.Commit();
        bool complete=ids.Count<limit||ids[^1]==throughId;
        return new(complete?throughId:ids[^1],complete,ids.Count,deleted);
    }
}
