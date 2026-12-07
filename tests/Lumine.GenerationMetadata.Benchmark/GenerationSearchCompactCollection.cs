using System.Globalization;
using Microsoft.Data.Sqlite;

internal static partial class GenerationSearchContractSmoke
{
    // Bounded visited dictionary rows, not just bounded deleted rows.
    // Advance a fixed high-water sweep; terms orphaned behind cursor are
    // rediscovered next sweep. No refcount synchronization or cached term IDs.
    private static (long Next,int Visited,int Deleted) CollectTerms(SqliteConnection c,long after,long through,
        int limit,CancellationToken token)
    {
        if(after<0||through<after||limit is <1 or >128)throw new ArgumentOutOfRangeException(nameof(limit));
        token.ThrowIfCancellationRequested();
        using var tx=c.BeginTransaction();
        var ids=new List<long>(limit);
        using(var page=c.CreateCommand())
        {
            page.Transaction=tx;
            page.CommandText="SELECT id FROM search_term WHERE id>$after AND id<=$through ORDER BY id LIMIT $limit";
            page.Parameters.AddWithValue("$after",after);page.Parameters.AddWithValue("$through",through);
            page.Parameters.AddWithValue("$limit",limit);
            using var reader=page.ExecuteReader();
            while(reader.Read())ids.Add(reader.GetInt64(0));
        }
        int deleted=0;
        using(var remove=c.CreateCommand())
        {
            remove.Transaction=tx;
            remove.CommandText="DELETE FROM search_term WHERE id=$id AND NOT EXISTS(SELECT 1 FROM compact_value WHERE term_id=$id)";
            var id=remove.Parameters.Add("$id",SqliteType.Integer);
            foreach(long candidate in ids)
            {
                token.ThrowIfCancellationRequested();id.Value=candidate;deleted+=remove.ExecuteNonQuery();
            }
        }
        token.ThrowIfCancellationRequested();tx.Commit();
        return (ids.Count<limit?through:ids[^1],ids.Count,deleted);
    }
    private static void CheckCompactCollection(SqliteConnection c,CancellationToken token)
    {
        long Scalar(string sql)
        {using var cmd=c.CreateCommand();cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);}
        // More than two full pages, including shared live terms and dead terms.
        using(var tx=c.BeginTransaction())
        {
            for(int i=0;i<257;i++)Execute(c,tx,"INSERT INTO search_term(value) VALUES($p0);","orphan-829-"+i);
            tx.Commit();
        }
        long horizon=Scalar("SELECT max(id) FROM search_term");
        Execute(c,null,"INSERT INTO search_term(value) VALUES($p0);","late-829");
        long nextHorizon=Scalar("SELECT max(id) FROM search_term");
        if(nextHorizon<=horizon)throw new InvalidOperationException("late term not above horizon");
        long after=0;int visited=0,deleted=0,pages=0;
        while(after<horizon)
        {
            var page=CollectTerms(c,after,horizon,128,token);
            if(page.Next<=after||page.Next>horizon||page.Visited>128||page.Deleted>page.Visited||++pages>4)
                throw new InvalidOperationException("829 bounded dictionary collection");
            after=page.Next;visited+=page.Visited;deleted+=page.Deleted;
        }
        if(deleted<257||Scalar("SELECT count(*) FROM search_term")!=3||
            Scalar("SELECT count(*) FROM search_term WHERE value='late-829'")!=1||
            Scalar("SELECT count(*) FROM compact_value v LEFT JOIN search_term t ON t.id=v.term_id WHERE t.id IS NULL")!=0)
            throw new InvalidOperationException("829 dictionary retained shared/live or late terms");
        using(var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            try{CollectTerms(c,0,nextHorizon,128,cancel.Token);throw new InvalidOperationException("cancel ignored");}
            catch(OperationCanceledException){}
        }
        if(Scalar("SELECT count(*) FROM search_term")!=3)throw new InvalidOperationException("cancelled collection changed rows");
        var final=CollectTerms(c,0,nextHorizon,128,token);
        if(final.Deleted!=1||Scalar("SELECT count(*) FROM search_term")!=2)
            throw new InvalidOperationException("late term not collected in next sweep");
        // Re-intern a previously removed literal; do not retain its old numeric ID.
        Execute(c,null,"INSERT INTO search_term(value) VALUES($p0) ON CONFLICT(value) DO NOTHING;","latest");
        if(Scalar("SELECT count(*) FROM search_term WHERE value='latest'")!=1)
            throw new InvalidOperationException("re-intern failed");
        CollectTerms(c,0,Scalar("SELECT max(id) FROM search_term"),128,token);
        if(Scalar("SELECT count(*) FROM search_term")!=2)throw new InvalidOperationException("re-intern cleanup");
        Console.WriteLine($"[metadata-829-compact-gc] PASS visited={visited} deleted={deleted} pages={pages} max_page=128 late=1 shared_retained=2");
    }
}
