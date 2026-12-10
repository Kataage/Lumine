using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using Microsoft.Data.Sqlite;

// Isolated research database. No production schema, cache or repository changes.
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
if (args.Length != 1 || !int.TryParse(args[0], out int count) ||
    count is not (4000 or 10000 or 100000 or 400000))
    throw new ArgumentException("Expected 4000, 10000, 100000 or 400000.");
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
var token = timeout.Token;
string root = Path.Combine(Path.GetTempPath(), "lumine-similarity-probe-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    foreach (bool dense in new[] { false, true })
        Run(count, dense, Path.Combine(root, dense ? "dense.db" : "uniform.db"), token);
    Console.WriteLine($"[similarity-843-store-suite] PASS count={count}");
}
finally
{
    SqliteConnection.ClearAllPools();
    Directory.Delete(root, true);
}

static void Require(bool condition, string detail)
{
    if (!condition) throw new InvalidOperationException("#843 persistent candidate comparison: " + detail);
}
static SqliteConnection Open(string path, SqliteOpenMode mode)
{
    var c = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = path, Mode = mode, Pooling = false }.ToString());
    c.Open();
    return c;
}
static void Execute(SqliteConnection c, string sql)
{
    using var cmd = c.CreateCommand();
    cmd.CommandText = sql;
    cmd.ExecuteNonQuery();
}
static void Run(int count, bool dense, string path, CancellationToken token)
{
    const int pageSize = 1024, radius = 6, cap = 64;
    ulong query = dense ? 0UL : 0x3784a9501d2c63efUL;
    var keys = new ulong[count];
    var random = new Random(843);
    var bytes = new byte[8];
    for (int i = 0; i < count; i++)
    {
        random.NextBytes(bytes);
        keys[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        if (dense && i % 4 == 0) keys[i] &= 0xffff;
    }
    keys[0] = query;
    for (int i = 1; i <= 20; i++) keys[i] = query ^ (1UL << (i-1));
    keys[21] = query ^ 0x0101010101010000UL; // distance 6
    keys[22] = query ^ 0x0101010101010100UL; // distance 7
    // Independent fixture truth: every 31st is stale, 37th unavailable,
    // 41st wrong algorithm version, 43rd missing. Use 1-based asset IDs.
    bool Present(long id) => id % 43 != 0;
    bool Ready(long id) => Present(id) && id % 31 != 0 && id % 37 != 0 && id % 41 != 0;
    var clock = Stopwatch.StartNew();
    using (var c = Open(path, SqliteOpenMode.ReadWriteCreate))
    {
        Execute(c, """
            PRAGMA foreign_keys=ON;
            CREATE TABLE asset(
                library_id INTEGER NOT NULL, id INTEGER NOT NULL,
                revision INTEGER NOT NULL, PRIMARY KEY(library_id,id)
            ) WITHOUT ROWID;
            CREATE TABLE signature(
                library_id INTEGER NOT NULL, asset_id INTEGER NOT NULL,
                revision INTEGER NOT NULL, algorithm INTEGER NOT NULL,
                status INTEGER NOT NULL, hash INTEGER NOT NULL,
                PRIMARY KEY(library_id,asset_id),
                FOREIGN KEY(library_id,asset_id) REFERENCES asset(library_id,id) ON DELETE CASCADE
            ) WITHOUT ROWID;
            """);
        using var tx = c.BeginTransaction();
        using var a = c.CreateCommand();
        using var s = c.CreateCommand();
        a.Transaction=tx; s.Transaction=tx;
        a.CommandText="INSERT INTO asset VALUES($lib,$id,$revision)";
        s.CommandText="INSERT INTO signature VALUES($lib,$id,$revision,$algorithm,$status,$hash)";
        foreach (string name in new[] {"$lib","$id","$revision"}) a.Parameters.AddWithValue(name,0L);
        foreach (string name in new[] {"$lib","$id","$revision","$algorithm","$status","$hash"}) s.Parameters.AddWithValue(name,0L);
        a.Prepare();s.Prepare();
        void Add(long library,long id,ulong key,bool present,long revision,long algorithm,long status)
        {
            a.Parameters["$lib"].Value=library;
            a.Parameters["$id"].Value=id;
            a.Parameters["$revision"].Value=2L;
            a.ExecuteNonQuery();
            if (!present) return;
            s.Parameters["$lib"].Value=library;
            s.Parameters["$id"].Value=id;
            s.Parameters["$revision"].Value=revision;
            s.Parameters["$algorithm"].Value=algorithm;
            s.Parameters["$status"].Value=status;
            s.Parameters["$hash"].Value=unchecked((long)key);
            s.ExecuteNonQuery();
        }
        for (int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            long id=i+1L;
            Add(1,id,keys[i],Present(id),id%31==0?1:2,id%41==0?1:2,id%37==0?0:1);
        }
        // Same IDs and same exact hash in another library must never leak.
        for(int i=1;i<=128;i++)Add(2,i,query,true,2,2,1);
        tx.Commit();
    }
    double seedMs=clock.Elapsed.TotalMilliseconds;
    long dbBytes=new FileInfo(path).Length;
    // Keep an independent expected oracle. This allocation is test-only,
    // excluded from the raw compact snapshot and bounded top-K accounting.
    var expected = Enumerable.Range(0,count).Where(i=>Ready(i+1L))
        .Select(i=>new Hit(i+1L,BitOperations.PopCount(keys[i]^query)))
        .Where(x=>x.Distance<=radius).OrderBy(x=>x.Distance).ThenBy(x=>x.Id).ToArray();
    Require(expected.Any(x=>x.Id==22&&x.Distance==6)&&!expected.Any(x=>x.Id==23),"radius boundary");
    long readyCount=Enumerable.Range(1,count).LongCount(i=>Ready(i));
    long expectedHits=expected.LongLength;
    var expectedTop=expected.Take(cap).ToArray();
    using (var c=Open(path,SqliteOpenMode.ReadOnly))
    {
        using var tx=c.BeginTransaction(deferred:true);
        using var cmd=c.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT s.asset_id,s.hash
            FROM signature s JOIN asset a ON a.library_id=s.library_id AND a.id=s.asset_id
            WHERE s.library_id=$lib AND s.asset_id>$after
              AND a.revision=s.revision AND s.algorithm=2 AND s.status=1
            ORDER BY s.asset_id LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$lib",1L);
        cmd.Parameters.AddWithValue("$after",0L);
        cmd.Parameters.AddWithValue("$limit",pageSize);
        cmd.Prepare();
        void Rows(Action<long,ulong> emit,CancellationToken cancel)
        {
            long after=0;
            while(true)
            {
                cancel.ThrowIfCancellationRequested();
                cmd.Parameters["$after"].Value=after;
                using var reader=cmd.ExecuteReader();
                int n=0;
                while(reader.Read())
                {
                    cancel.ThrowIfCancellationRequested();
                    long id=reader.GetInt64(0);
                    Require(id>after,"strict keyset progress");
                    after=id;n++;
                    emit(id,unchecked((ulong)reader.GetInt64(1)));
                }
                if(n<pageSize)return;
            }
        }
        (long Count,Hit[] Top) ScanRows(CancellationToken cancel)
        {
            var top=new BoundedTop(cap);
            Rows((id,key)=>top.Consider(id,BitOperations.PopCount(query^key),radius),cancel);
            return top.Result();
        }
        void Verify((long Count,Hit[] Top) value)
            =>Require(value.Count==expectedHits&&value.Top.SequenceEqual(expectedTop),"exact count and deterministic top-K parity");
        clock.Restart();
        var first=ScanRows(token);
        double firstMs=clock.Elapsed.TotalMilliseconds;
        Verify(first);
        clock.Restart();
        // One explicit read snapshot only. Never reuse this array across a
        // new catalog revision/transaction; no production cache invalidation claim.
        var ids=new long[checked((int)readyCount)];
        var hashes=new ulong[ids.Length];
        int loaded=0;
        Rows((id,key)=>
        {
            Require(loaded<ids.Length&&Ready(id)&&key==keys[checked((int)id-1)],"scope/revision/readiness/encoding");
            ids[loaded]=id;hashes[loaded]=key;loaded++;
        },token);
        Require(loaded==ids.Length,"all ready rows loaded");
        double loadMs=clock.Elapsed.TotalMilliseconds;
        (long Count,Hit[] Top) ScanPacked(CancellationToken cancel)
        {
            var top=new BoundedTop(cap);
            for(int i=0;i<ids.Length;i++)
            {
                if((i&1023)==0)cancel.ThrowIfCancellationRequested();
                top.Consider(ids[i],BitOperations.PopCount(query^hashes[i]),radius);
            }
            return top.Result();
        }
        double[] rowTimes=new double[7],packedTimes=new double[7];
        for(int trial=0;trial<7;trial++)
        {
            clock.Restart();var row=ScanRows(token);rowTimes[trial]=clock.Elapsed.TotalMilliseconds;Verify(row);
            clock.Restart();var packed=ScanPacked(token);packedTimes[trial]=clock.Elapsed.TotalMilliseconds;Verify(packed);
        }
        // Deterministic mid-read cancellation after 1025 eligible rows;
        // reader must be disposed and an independent retry must succeed.
        using(var stop=new CancellationTokenSource())
        {
            int visited=0;
            try
            {
                Rows((_,_)=>{if(++visited==1025)stop.Cancel();},stop.Token);
                throw new InvalidOperationException("mid-read cancellation ignored");
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested)
            {Require(visited==1025,"cancel on actual row boundary");}
        }
        Verify(ScanRows(token));
        Array.Sort(rowTimes);Array.Sort(packedTimes);
        using var process=Process.GetCurrentProcess();
        Console.WriteLine($"[similarity-843-store] count={count} dense={dense} ready={readyCount} hits={expectedHits} top={first.Top.Length} page={pageSize} db_bytes={dbBytes} packed_bytes={16L*ids.Length} seed_ms={seedMs:F3} first_read_ms={firstMs:F3} load_ms={loadMs:F3} rows_median_ms={rowTimes[3]:F3} rows_max_ms={rowTimes[^1]:F3} packed_median_ms={packedTimes[3]:F3} packed_max_ms={packedTimes[^1]:F3} process_ws={process.WorkingSet64} process_lifetime_peak_ws={process.PeakWorkingSet64}");
        tx.Commit();
    }
    // A changed source revision must disappear from a fresh read. This
    // illustrates invalidating old candidates, not an actual catalog API.
    using (var c=Open(path,SqliteOpenMode.ReadWrite))
        Execute(c,"UPDATE asset SET revision=revision+1 WHERE library_id=1 AND id=1");
    using (var c=Open(path,SqliteOpenMode.ReadOnly))
    using (var cmd=c.CreateCommand())
    {
        cmd.CommandText="""
            SELECT count(*) FROM signature s JOIN asset a ON a.library_id=s.library_id AND a.id=s.asset_id
            WHERE s.library_id=1 AND s.asset_id=1 AND a.revision=s.revision AND s.algorithm=2 AND s.status=1
            """;
        Require(Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture)==0,"stale candidate excluded on reopen");
    }
}
internal readonly record struct Hit(long Id,int Distance);
internal sealed class BoundedTop(int cap)
{
    private readonly PriorityQueue<Hit,(int Distance,long Id)> _queue=new();
    private long _count;
    internal void Consider(long id,int distance,int radius)
    {
        if(distance>radius)return;
        _count++;
        var hit=new Hit(id,distance);
        var priority=(-distance,-id);
        if(_queue.Count<cap)_queue.Enqueue(hit,priority);
        else if(_queue.TryPeek(out _,out var worst)&&priority.CompareTo(worst)>0)
        {
            _queue.Dequeue();
            _queue.Enqueue(hit,priority);
        }
    }
    internal (long Count,Hit[] Top) Result() =>
        (_count,_queue.UnorderedItems.Select(x=>x.Element).OrderBy(x=>x.Distance).ThenBy(x=>x.Id).ToArray());
}
