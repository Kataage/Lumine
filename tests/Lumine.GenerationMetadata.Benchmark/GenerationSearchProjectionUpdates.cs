using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

internal static partial class GenerationSearchContractSmoke
{
    // Bounded value-row update cost on the actual persisted-corpus projection.
    // Not full document publication or source ingestion; reverse all edits per arm.
    private static void MeasureValueUpdates(SqliteConnection c,Process process,string path,bool indexed,
        string mode,CancellationToken token)
    {
        const string marker="829-change-marker";
        var rows=new List<(long Id,string Value)>(128);
        using(var select=c.CreateCommand())
        {
            select.CommandText="SELECT id,value FROM search_value WHERE field=$field AND instr(value,char(0))=0 ORDER BY id LIMIT 128";
            select.Parameters.AddWithValue("$field",(int)Field.Positive);
            using var reader=select.ExecuteReader();
            while(reader.Read())rows.Add((reader.GetInt64(0),reader.GetString(1)));
        }
        if(rows.Count!=128)throw new InvalidOperationException("829 update fixture requires 128 prompt rows");
        long Scalar(string sql)
        {
            using var cmd=c.CreateCommand();cmd.CommandText=sql;
            cmd.Parameters.AddWithValue("$marker",marker);
            return Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);
        }
        // Quote marker as literal FTS expression; don't interpret its hyphens.
        long PostingCount()
        {
            using var cmd=c.CreateCommand();cmd.CommandText="SELECT count(*) FROM search_text WHERE search_text MATCH $phrase";
            cmd.Parameters.AddWithValue("$phrase","\""+marker+"\"");
            return Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);
        }
        void Check(int expected)
        {
            if(Scalar("SELECT count(*) FROM search_value WHERE instr(value,$marker)>0")!=expected||
                (indexed&&PostingCount()!=expected))
                throw new InvalidOperationException("829 update posting parity "+mode);
        }
        Check(0);
        Execute(c,null,"PRAGMA wal_checkpoint(TRUNCATE);");
        long before=new FileInfo(path).Length;
        var resources=new Resources(process,path);
        var wall=Stopwatch.StartNew();
        var samples=new List<double>(8);
        foreach(bool restore in new[]{false,true})
        {
            for(int start=0;start<rows.Count;start+=32)
            {
                token.ThrowIfCancellationRequested();
                long tick=Stopwatch.GetTimestamp();
                using var tx=c.BeginTransaction();
                foreach(var row in rows.Skip(start).Take(32))
                {
                    using var cmd=c.CreateCommand();cmd.Transaction=tx;
                    cmd.CommandText="UPDATE search_value SET value=$value WHERE id=$id AND value<>$value";
                    cmd.Parameters.AddWithValue("$id",row.Id);
                    cmd.Parameters.AddWithValue("$value",restore?row.Value:row.Value+" "+marker);
                    if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("829 expected one changed row");
                }
                tx.Commit();samples.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                resources.Sample();
            }
            Check(restore?0:rows.Count);
        }
        wall.Stop();resources.Print("829_value_updates_"+mode,wall.Elapsed.TotalMilliseconds);
        // Same-value writes must not execute UPDATE triggers.
        using(var tx=c.BeginTransaction())
        {
            foreach(var row in rows)
            {
                using var cmd=c.CreateCommand();cmd.Transaction=tx;
                cmd.CommandText="UPDATE search_value SET value=$value WHERE id=$id AND value<>$value";
                cmd.Parameters.AddWithValue("$id",row.Id);cmd.Parameters.AddWithValue("$value",row.Value);
                if(cmd.ExecuteNonQuery()!=0)throw new InvalidOperationException("829 no-op update");
            }
            tx.Commit();
        }
        Check(0);
        Execute(c,null,"PRAGMA wal_checkpoint(TRUNCATE);");
        samples.Sort();
        Console.WriteLine($"[metadata-829-update] mode={mode} rows={rows.Count} changed={2*rows.Count} noop_changed=0 batches={samples.Count} p50_ms={samples[3]:F3} p95_ms={samples[^1]:F3} max_ms={samples[^1]:F3} db_growth={new FileInfo(path).Length-before} restored=true");
    }
}
