using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

internal static partial class GenerationSearchContractSmoke
{
    // One NFC string per distinct value, all observation rows retained.
    // No managed dictionary of unbounded corpus text and no hashes/aliases.
    private static void CreateCompactValues(SqliteConnection c)=>Execute(c,null,"""
        CREATE TABLE search_term(id INTEGER PRIMARY KEY,value TEXT NOT NULL UNIQUE);
        CREATE TABLE compact_value(
            id INTEGER PRIMARY KEY,asset_id INTEGER NOT NULL,ordinal INTEGER NOT NULL,
            field INTEGER NOT NULL,role TEXT NOT NULL,term_id INTEGER NOT NULL REFERENCES search_term(id) ON DELETE RESTRICT);
        CREATE INDEX compact_stage ON compact_value(asset_id,ordinal,field,role,term_id);
        -- Term-first serves both field equality and reference-existence checks.
        CREATE INDEX compact_exact ON compact_value(term_id,field,asset_id,ordinal,role);
        """);
    private static void CopyCompactValues(SqliteConnection c,SqliteTransaction tx,string schema,long after,long through)
    {
        if(schema is not ("main" or "original"))throw new ArgumentException("Fixed schema only.");
        // Same transaction for intern and references. No INSERT OR REPLACE.
        Execute(c,tx,"INSERT INTO search_term(value) SELECT DISTINCT value FROM "+schema+
            ".search_value WHERE asset_id>$p0 AND asset_id<=$p1 ON CONFLICT(value) DO NOTHING;",after,through);
        Execute(c,tx,"INSERT INTO compact_value(id,asset_id,ordinal,field,role,term_id) "+
            "SELECT v.id,v.asset_id,v.ordinal,v.field,v.role,t.id FROM "+schema+
            ".search_value v JOIN search_term t ON t.value=v.value WHERE v.asset_id>$p0 AND v.asset_id<=$p1;",after,through);
    }
    private static void CompareCompact(SqliteConnection baseline,SqliteConnection c,string baselinePath,string path,int count,long horizon,
        (string Name,Query Q)[] queries,List<long>[] expected,long baselineBytes,CancellationToken token)
    {
        // Both independently built from the same decoded persisted document.
        // Attachment is for read-only observation parity, not publication.
        Execute(c,null,"ATTACH DATABASE $p0 AS original;",baselinePath);
        long Scalar(string sql)
        {using var cmd=c.CreateCommand();cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);}
        if(Scalar("SELECT count(*) FROM search_doc")!=count||
            Scalar("SELECT count(*) FROM compact_value")!=Scalar("SELECT count(*) FROM original.search_value")||
            Scalar("SELECT count(*) FROM search_stage")!=Scalar("SELECT count(*) FROM original.search_stage"))
            throw new InvalidOperationException("829 compact counts");
        // Compare every observation by stable ID and original literal, not a hash.
        if(Scalar("""
            SELECT count(*) FROM original.search_value v
            LEFT JOIN compact_value k ON k.id=v.id
            LEFT JOIN search_term t ON t.id=k.term_id
            WHERE k.id IS NULL OR t.id IS NULL OR k.asset_id<>v.asset_id OR k.ordinal<>v.ordinal
              OR k.field<>v.field OR k.role<>v.role OR t.value<>v.value;
            """)!=0)throw new InvalidOperationException("829 compact observation parity");
        Execute(c,null,"DETACH DATABASE original;");
        Execute(c,null,"PRAGMA wal_checkpoint(TRUNCATE);");
        long bytes=new FileInfo(path).Length;
        Console.WriteLine($"[metadata-829-compact] count={count} values={Scalar("SELECT count(*) FROM compact_value")} terms={Scalar("SELECT count(*) FROM search_term")} db_bytes={bytes} baseline_bytes={baselineBytes} direct=true");
        using(var stats=c.CreateCommand())
        {
            stats.CommandText="""
                SELECT v.field,count(*),count(DISTINCT v.term_id),sum(length(CAST(t.value AS BLOB)))
                FROM compact_value v JOIN search_term t ON t.id=v.term_id GROUP BY v.field ORDER BY v.field;
                """;
            using var reader=stats.ExecuteReader();
            while(reader.Read())Console.WriteLine($"[metadata-829-compact-field] field={reader.GetInt32(0)} values={reader.GetInt64(1)} terms={reader.GetInt64(2)} logical_bytes={reader.GetInt64(3)}");
        }
        // Paired same-host measurement, alternate layout order by query.
        // Three trials per layout/plan/range to keep existing 40-minute budget.
        for(int i=0;i<queries.Length;i++)
        foreach(var mode in new[]{SearchPlan.Correlated,SearchPlan.ValueCandidates})
        foreach(bool compact in (i%2==0?new[]{false,true}:new[]{true,false}))
        foreach(int? limit in new int?[]{64,null})
        {
            token.ThrowIfCancellationRequested();
            var (name,query)=queries[i];
            int need=limit is int n?Math.Min(n,expected[i].Count):expected[i].Count;
            var samples=new double[3];
            for(int trial=0;trial<samples.Length;trial++)
            {
                using var command=BuildSearchCommand(compact?c:baseline,query,plan:mode,
                    throughId:horizon,pageSize:limit,compact:compact);
                long tick=Stopwatch.GetTimestamp();int seen=0;
                using(var reader=command.ExecuteReader())
                    while(reader.Read())
                    {
                        token.ThrowIfCancellationRequested();
                        if(seen>=need||reader.GetInt64(0)!=expected[i][seen++])
                            throw new InvalidOperationException("829 compact ordered parity "+name);
                    }
                samples[trial]=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                if(seen!=need)throw new InvalidOperationException("829 compact missing matches "+name);
            }
            Array.Sort(samples);
            Console.WriteLine($"[metadata-829-compact-query] layout={(compact?"dictionary":"inline")} mode={mode} query={name} range={(limit is null?"all":"first64")} matches={need} n=3 p50_ms={samples[1]:F3} max_ms={samples[^1]:F3}");
        }
        Console.WriteLine($"[metadata-829-compact] PASS count={count} exact observations and ordered search parity");
    }
}
