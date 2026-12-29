using System.Diagnostics;
using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

// Diagnostic only. The existing actual catalog is populated with current
// compressed metadata. Append a small separate catalog-only library to expose
// the inactive-prefix cost. No source extraction from these synthetic paths.
internal static class ScopedDiscoveryBenchmark
{
    private const string CandidateIndex = "idx_assets_generation_library_id_candidate";
    private static readonly string ScopedSql = LibraryRepository.GenerationMetadataDiscoverySql.Replace(
        "WHERE a.id > $after AND a.id <= $through",
        "WHERE a.library_id = $library AND a.id > $after AND a.id <= $through",
        StringComparison.Ordinal);

    // Identical query used by the opt-in repository path.
    private static string BuildWindowSql() => LibraryRepository.GenerationMetadataWindowSql;

    internal static async Task RunAsync(LibraryDatabase db, LibraryRepository repo, Process process,
        string dbPath, string root, long denseLibraryId, int count, CancellationToken token)
    {
        if (ScopedSql == LibraryRepository.GenerationMetadataDiscoverySql)
            throw new InvalidOperationException("Scoped SQL anchor changed.");
        int smallCount = Math.Max(1, count / 100);
        string otherRoot = Path.Combine(root, "scope-fixture");
        Directory.CreateDirectory(otherRoot);
        var small = await repo.RegisterLibraryAsync("Scope diagnostic only", otherRoot, token);
        var stamp = DateTimeOffset.UtcNow;
        for (int start = 0; start < smallCount; start += 128)
        {
            var batch = new List<AssetUpsert>(128);
            for (int i = start; i < Math.Min(start + 128, smallCount); i++)
                batch.Add(new AssetUpsert($"scope-{i:D6}.png", 1024, stamp));
            await repo.UpsertAssetsAsync(small.Id, batch, token);
        }
        Require(await repo.CountAssetsAsync(small.Id,token)==smallCount, "small scope count");
        await db.CheckpointAsync(token);
        long beforeBytes = new FileInfo(dbPath).Length;
        long horizon = await repo.GetGenerationMetadataDiscoveryHorizonAsync(token);

        // Compare both sparse and dominant scope on identical rows, before
        // and after an experimental index. Do not retain an ID list in memory.
        var baselineSmall = await MeasureAsync(db,process,dbPath,small.Id,horizon,smallCount,
            count+smallCount,false,"global_small",token);
        var baselineDense = await MeasureAsync(db,process,dbPath,denseLibraryId,horizon,count,
            count+smallCount,false,"global_dense",token);
        var noIndexSmall = await MeasureAsync(db,process,dbPath,small.Id,horizon,smallCount,
            smallCount,true,"scoped_existing_small",token);
        var noIndexDense = await MeasureAsync(db,process,dbPath,denseLibraryId,horizon,count,
            count,true,"scoped_existing_dense",token);
        Require(baselineSmall==noIndexSmall && baselineDense==noIndexDense,
            "existing scoped query preserves exact ordered rows and cache states");

        // No-index candidate: compare identical sparse/dense windows before
        // any trial writes or DDL, repeat after index removal below.
        Require(await MeasureWindowAsync(db,process,dbPath,small.Id,horizon,0,smallCount,
            count+smallCount,"window_small_a",token)==baselineSmall,"window sparse exact");
        Require(await MeasureWindowAsync(db,process,dbPath,denseLibraryId,horizon,0,count,
            count+smallCount,"window_dense_a",token)==baselineDense,"window dense exact");

        // ABBA production repository write trials on the same disposable catalog.
        // Same rows, batch sizes and source revisions; never touch dense assets.
        int writeCount = Math.Min(count, 10000);
        await MeasureWritesAsync(db,repo,process,dbPath,small.Id,smallCount,writeCount,stamp,"baseline_a",token);

        // Test-only DDL on disposable fixture, never a production migration.
        beforeBytes = new FileInfo(dbPath).Length;
        var resources = new Resources(process,dbPath);
        var elapsed = Stopwatch.StartNew();
        await using (var connection = await db.OpenConnectionAsync(token))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"CREATE INDEX {CandidateIndex} ON assets(library_id,id);";
            await command.ExecuteNonQueryAsync(token);
        }
        elapsed.Stop();
        resources.Print("827_candidate_index_create",elapsed.Elapsed.TotalMilliseconds);
        await db.CheckpointAsync(token);
        long afterBytes = new FileInfo(dbPath).Length;
        Console.WriteLine($"[metadata-827-scope] index_create_ms={elapsed.Elapsed.TotalMilliseconds:F3} db_before={beforeBytes} db_after={afterBytes} db_growth={afterBytes-beforeBytes}");

        var indexedSmall = await MeasureAsync(db,process,dbPath,small.Id,horizon,smallCount,
            smallCount,true,"scoped_index_small",token);
        var indexedDense = await MeasureAsync(db,process,dbPath,denseLibraryId,horizon,count,
            count,true,"scoped_index_dense",token);
        Require(indexedSmall==baselineSmall && indexedDense==baselineDense,
            "candidate index preserves exact ordered rows and cache states");

        await MeasureWritesAsync(db,repo,process,dbPath,small.Id,smallCount,writeCount,stamp,"indexed_a",token);
        await MeasureWritesAsync(db,repo,process,dbPath,small.Id,smallCount,writeCount,stamp,"indexed_b",token);

        // Repeat no-index arms after removing the index, to expose ordering
        // and cache effects. File length after drop need not shrink.
        await using (var connection = await db.OpenConnectionAsync(token))
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = $"DROP INDEX {CandidateIndex};";
            await command.ExecuteNonQueryAsync(token);
        }
        Require(await MeasureAsync(db,process,dbPath,small.Id,horizon,smallCount,
            smallCount,true,"scoped_existing_small_repeat",token)==baselineSmall,
            "repeat scope exact");
        Require(await MeasureAsync(db,process,dbPath,denseLibraryId,horizon,count,
            count,true,"scoped_existing_dense_repeat",token)==baselineDense,
            "repeat dense exact");
        await MeasureWritesAsync(db,repo,process,dbPath,small.Id,smallCount,writeCount,stamp,"baseline_b",token);
        Require(await MeasureWindowAsync(db,process,dbPath,denseLibraryId,horizon,0,count,
            count+smallCount,"window_dense_b",token)==baselineDense,"window dense repeat exact");
        Require(await MeasureWindowAsync(db,process,dbPath,small.Id,horizon,0,smallCount,
            count+smallCount,"window_small_b",token)==baselineSmall,"window sparse repeat exact");
        // Exact full-column parity outside timed arms. Check current compressed
        // envelopes and the sparse tail, not just a rolling state checksum.
        foreach(int limit in new[]{1,8,128})
        {
            await VerifyWindowPageParityAsync(db,denseLibraryId,0,horizon,limit,token);
            await VerifyWindowPageParityAsync(db,small.Id,Math.Max(0,horizon-smallCount-1),horizon,limit,token);
        }
        foreach(var (scope,expected,name) in new[]{(small.Id,smallCount,"small"),(denseLibraryId,count,"dense")})
        {
            var a=await MeasureRepositoryScopeAsync(repo,process,dbPath,scope,horizon,count+smallCount,expected,false,name+"_global_a",token);
            var b=await MeasureRepositoryScopeAsync(repo,process,dbPath,scope,horizon,count+smallCount,expected,true,name+"_adaptive_a",token);
            var c=await MeasureRepositoryScopeAsync(repo,process,dbPath,scope,horizon,count+smallCount,expected,true,name+"_adaptive_b",token);
            var e=await MeasureRepositoryScopeAsync(repo,process,dbPath,scope,horizon,count+smallCount,expected,false,name+"_global_b",token);
            Require(a==b&&a==c&&a==e,"actual repository adaptive parity");
        }
        await TestWindowEdgesAsync(db,repo,process,dbPath,root,stamp,token);
        await MeasureMixedDensityAsync(process,root,stamp,token);
        Console.WriteLine($"[metadata-827-index-writes] PASS count_per_arm={writeCount} arms=4 exact_counts=true order=ABBA");
        Console.WriteLine($"[metadata-827-scope] PASS dense={count} small={smallCount} total={count+smallCount} exact_rows_and_states=true candidate_removed=true");
    }

    private static async Task<(long Scanned,long Matched,long Current,long Candidates,ulong Digest)> MeasureRepositoryScopeAsync(
        LibraryRepository repo,Process process,string dbPath,long scope,long horizon,int expectedScanned,int expectedMatched,
        bool adaptive,string mode,CancellationToken token)
    {
        var resources=new Resources(process,dbPath);
        var wall=Stopwatch.StartNew();
        long after=0,scanned=0,matched=0,current=0,candidates=0,pages=0,windows=0;
        ulong digest=14695981039346656037UL;
        bool useWindow=false;
        int emptyWide=0;
        while(true)
        {
            var page=await repo.DiscoverScopedGenerationMetadataAsync(scope,after,horizon,128,useWindow,token);
            Require(page.Scanned<=128&&page.Matched<=page.Scanned&&page.NextAfterId>after,"actual scoped cursor and bound");
            scanned+=page.Scanned;matched+=page.Matched;current+=page.Current;candidates+=page.Items.Count;
            pages++;if(useWindow)windows++;
            foreach(var item in page.Items)
            {
                Require(item.Source.LibraryId==scope,"actual scoped candidate");
                digest=unchecked((digest^(ulong)item.Source.AssetId)*1099511628211UL);
                digest=unchecked((digest^(ulong)item.Kind)*1099511628211UL);
            }
            if(pages%32==0)resources.Sample();
            if(page.Completed)break;
            after=page.NextAfterId;
            emptyWide=GenerationMetadataIngestionPump.NextEmptyWidePages(emptyWide,128,page);
            useWindow=adaptive&&GenerationMetadataIngestionPump.UseConservativeWindow(emptyWide,128);
        }
        wall.Stop();resources.Print("827_repository_scope_"+mode,wall.Elapsed.TotalMilliseconds);
        Require(scanned==expectedScanned&&matched==expectedMatched,"actual scoped totals");
        Console.WriteLine($"[metadata-827-repository-scope] mode={mode} pages={pages} window_pages={windows} scanned={scanned} matched={matched} current={current} candidates={candidates} wall_ms={wall.Elapsed.TotalMilliseconds:F3} digest={digest}");
        return(scanned,matched,current,candidates,digest);
    }

    // Density changes along the actual rowid order. Compare legacy API,
    // filtered global, fixed window and two hysteresis policies on identical
    // immutable catalog-only rows. No timing pass threshold, no schema writes
    // during timed arms, and no source I/O. Both narrow and wide pump limits.
    private static async Task MeasureMixedDensityAsync(Process process,string root,
        DateTimeOffset stamp,CancellationToken token)
    {
        foreach(string shape in new[]{"clustered","alternating"})
        {
            string dir=Path.Combine(root,"mixed-density-"+shape);
            string activeRoot=Path.Combine(dir,"active"),foreignRoot=Path.Combine(dir,"foreign");
            Directory.CreateDirectory(activeRoot);Directory.CreateDirectory(foreignRoot);
            string path=Path.Combine(dir,"library.db");
            var db=new LibraryDatabase(path);
            await db.InitializeAsync(token);
            var repo=new LibraryRepository(db);
            var active=await repo.RegisterLibraryAsync("Density active",activeRoot,token);
            var foreign=await repo.RegisterLibraryAsync("Density foreign",foreignRoot,token);
            const int width=128,pageCount=32;
            int expected=0;
            int[] densities={0,16,32,64,96,128,64,16};
            for(int page=0;page<pageCount;page++)
            {
                int n=shape=="clustered"?densities[page/4]:page%2==0?16:112;
                expected+=n;
                // Eight-row chunks interleave libraries, so page-size8 can
                // observe a different distribution from page-size128.
                int insertedActive=0;
                for(int start=0;start<width;start+=8)
                {
                    int activeHere=(start+8)*n/width-start*n/width;
                    var a=new List<AssetUpsert>(8);var b=new List<AssetUpsert>(8);
                    for(int j=0;j<8;j++)
                    {
                        var item=new AssetUpsert($"density-{page:D2}-{start+j:D3}.png",1024,stamp);
                        if(j<activeHere)a.Add(item);else b.Add(item);
                    }
                    if(a.Count>0)Require(await repo.UpsertAssetsAsync(active.Id,a,token)==a.Count,"density active insert");
                    if(b.Count>0)Require(await repo.UpsertAssetsAsync(foreign.Id,b,token)==b.Count,"density foreign insert");
                    insertedActive+=a.Count;
                }
                Require(insertedActive==n,"density page exact");
            }
            Require(await repo.CountAssetsAsync(active.Id,token)==expected&&
                await repo.CountAssetsAsync(foreign.Id,token)==width*pageCount-expected,"density setup counts");
            long horizon=await repo.GetGenerationMetadataDiscoveryHorizonAsync(token);
            await db.CheckpointAsync(token);
            foreach(int limit in new[]{8,128})
            {
                string[] modes={"legacy","global","window","adaptive25_50","adaptive12_25","conservative"};
                GenerationMetadataDiscoveryItem[]? reference=null;
                for(int pass=0;pass<2;pass++)
                foreach(string mode in pass==0?modes:modes.Reverse())
                {
                    bool useWindow=mode=="window";
                    int emptyWide=0;
                    int scanned=0,matched=0,pages=0,windows=0,switches=0,misclassified=0;
                    long after=0;
                    var exact=new List<GenerationMetadataDiscoveryItem>(expected);
                    var samples=new List<double>(width*pageCount/limit+1);
                    var resources=new Resources(process,path);
                    var wall=Stopwatch.StartNew();
                    while(true)
                    {
                        token.ThrowIfCancellationRequested();
                        long begin=Stopwatch.GetTimestamp();
                        var page=mode=="legacy"
                            ?await repo.DiscoverGenerationMetadataAsync(after,horizon,limit,token)
                            :await repo.DiscoverScopedGenerationMetadataAsync(active.Id,after,horizon,limit,useWindow,token);
                        var items=mode=="legacy"?page.Items.Where(x=>x.Source.LibraryId==active.Id):page.Items;
                        int local=0;
                        foreach(var item in items)
                        {
                            Require(item.Source.LibraryId==active.Id&&item.Kind==GenerationMetadataDiscoveryKind.NeedsIdentity,
                                "density actual candidate");
                            exact.Add(item);local++;
                        }
                        samples.Add(Stopwatch.GetElapsedTime(begin).TotalMilliseconds);
                        Require(page.Scanned<=limit&&page.NextAfterId>after&&
                            (mode=="legacy"||local==page.Matched),"density bounded cursor and count");
                        scanned+=page.Scanned;matched+=local;pages++;
                        if(useWindow)windows++;
                        if((useWindow&&local*2>=page.Scanned)||(!useWindow&&local*4<=page.Scanned))misclassified++;
                        if(pages%32==0)resources.Sample();
                        if(page.Completed)break;
                        after=page.NextAfterId;
                        emptyWide=GenerationMetadataIngestionPump.NextEmptyWidePages(emptyWide,limit,page);
                        bool next=mode switch
                        {
                            "window"=>true,
                            "conservative"=>GenerationMetadataIngestionPump.UseConservativeWindow(emptyWide,limit),
                            "adaptive25_50"=>GenerationMetadataIngestionPump.NextScopedWindow(useWindow,page),
                            "adaptive12_25"=>page.Matched*8<=page.Scanned?true:page.Matched*4>=page.Scanned?false:useWindow,
                            _=>false
                        };
                        if(next!=useWindow)switches++;
                        useWindow=next;
                    }
                    wall.Stop();
                    resources.Print($"827_density_{shape}_{limit}_{mode}_{pass}",wall.Elapsed.TotalMilliseconds);
                    Require(scanned==width*pageCount&&matched==expected&&pages==width*pageCount/limit,
                        "density sweep exact counts");
                    if(mode=="conservative"&&limit==8)Require(windows==0,"conservative narrow always global");
                    if(reference is null)reference=exact.ToArray();
                    else Require(exact.SequenceEqual(reference),"density full candidate parity");
                    samples.Sort();
                    double Q(double p)=>samples[Math.Max(0,(int)Math.Ceiling(samples.Count*p)-1)];
                    Console.WriteLine($"[metadata-827-density] shape={shape} limit={limit} mode={mode} pass={pass} scanned={scanned} matched={matched} pages={pages} window_pages={windows} switches={switches} density_mismatch_pages={misclassified} wall_ms={wall.Elapsed.TotalMilliseconds:F3} p50_ms={Q(.5):F5} p95_ms={Q(.95):F5} p99_ms={Q(.99):F5} max_ms={samples[^1]:F5} exact=true");
                }
            }
        }
        Console.WriteLine("[metadata-827-density] PASS clustered/alternating, limits8/128, legacy/global/window/two adaptive thresholds/conservative, forward/reverse order");
    }

    private static async Task TestWindowEdgesAsync(LibraryDatabase db,LibraryRepository repo,
        Process process,string dbPath,string root,DateTimeOffset stamp,CancellationToken token)
    {
        var roots=new[]{"window-a","window-b","window-empty"};
        foreach(string name in roots)Directory.CreateDirectory(Path.Combine(root,name));
        var a=await repo.RegisterLibraryAsync("Window A",Path.Combine(root,roots[0]),token);
        var b=await repo.RegisterLibraryAsync("Window B",Path.Combine(root,roots[1]),token);
        var empty=await repo.RegisterLibraryAsync("Window empty",Path.Combine(root,roots[2]),token);
        long start=await repo.GetGenerationMetadataDiscoveryHorizonAsync(token);
        // Alternate IDs, then create holes and remove the high-water row.
        // Include an inactive library and a late insert beyond the fixed horizon.
        for(int i=0;i<130;i++)
        {
            await repo.UpsertAssetsAsync(a.Id,[new AssetUpsert($"a-{i:D3}.png",1024,stamp)],token);
            await repo.UpsertAssetsAsync(b.Id,[new AssetUpsert($"b-{i:D3}.png",1024,stamp)],token);
        }
        long horizon=await repo.GetGenerationMetadataDiscoveryHorizonAsync(token);
        Require(await repo.RemoveAssetAsync(a.Id,"a-000.png",token),"window first hole");
        Require(await repo.RemoveAssetAsync(b.Id,"b-129.png",token),"window horizon hole");
        Require(await repo.SetLibraryEnabledAsync(b.Id,false,token),"window disabled fixture");
        await repo.UpsertAssetsAsync(a.Id,[new AssetUpsert("late.png",1024,stamp)],token);
        var late=await repo.GetAssetAsync(a.Id,"late.png",token);
        Require(late is not null&&late.Id>horizon,"late row is genuinely beyond horizon");
        foreach(var (id,expected,mode) in new[]{(a.Id,129,"interleaved"),(b.Id,129,"disabled"),(empty.Id,0,"empty")})
        {
            var baseline=await MeasureAsync(db,process,dbPath,id,horizon,expected,258,false,
                "global_window_"+mode,token,start);
            Require(await MeasureWindowAsync(db,process,dbPath,id,horizon,start,expected,258,
                "window_"+mode,token)==baseline,"window edge exact "+mode);
        }
        foreach(int limit in new[]{1,8,128})
        foreach(long scope in new[]{a.Id,b.Id,empty.Id})
        {
            long after=start;
            for(int pages=0;;pages++)
            {
                Require(pages<=260,"exact parity finite horizon");
                var (last,done)=await VerifyWindowPageParityAsync(db,scope,after,horizon,limit,token);
                if(done)break;
                Require(last>after,"exact parity cursor advances");
                after=last;
            }
        }
        // A low-ID modification is observed next sweep, not lost forever
        // behind the cursor. Verify all columns incl. the revised source stamp.
        var old=await repo.GetAssetAsync(a.Id,"a-001.png",token)??throw new InvalidOperationException();
        await repo.UpsertAssetsAsync(a.Id,[new AssetUpsert("a-001.png",1025,stamp.AddSeconds(1))],token);
        var changed=await repo.GetAssetAsync(a.Id,"a-001.png",token);
        Require(changed is not null&&changed.Id==old.Id&&changed.SourceRevision==old.SourceRevision+1,
            "low ID revision advanced");
        await VerifyWindowPageParityAsync(db,a.Id,old.Id-1,horizon,8,token);
        await VerifyWindowPageParityAsync(db,a.Id,horizon,horizon,128,token);
        Console.WriteLine("[metadata-827-window-edges] PASS interleaved, disabled, empty, deleted horizon, late IDs, low-ID revision and empty final window; exact projection parity limits=1,8,128");
    }

    // One bounded page from each query on the same connection/read transaction,
    // compared cell by cell (including NULL, relative path, extension, revision,
    // size, timestamp and exact identity). No hash-only correctness assumption.
    private static async Task<(long Last,bool Done)> VerifyWindowPageParityAsync(
        LibraryDatabase db,long scope,long after,long horizon,int limit,CancellationToken token)
    {
        await using var connection=await db.OpenConnectionAsync(token);
        using var tx=connection.BeginTransaction(deferred:true);
        async Task<List<object[]>> ReadAsync(string sql,bool window)
        {
            await using var command=connection.CreateCommand();
            command.Transaction=tx;
            command.CommandText=sql;
            command.Parameters.AddWithValue("$after",after);
            command.Parameters.AddWithValue("$through",horizon);
            command.Parameters.AddWithValue("$limit",limit);
            command.Parameters.AddWithValue("$contract",GenerationMetadataVersions.ContractVersion);
            command.Parameters.AddWithValue("$parser",GenerationMetadataVersions.ParserVersion);
            if(window)command.Parameters.AddWithValue("$library",scope);
            var rows=new List<object[]>(limit+1);
            await using var reader=await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
            {
                token.ThrowIfCancellationRequested();
                Require(rows.Count<limit+(window?1:0),"exact projection row bound");
                var cells=new object[reader.FieldCount];
                Require(reader.GetValues(cells)==cells.Length,"complete row");
                rows.Add(cells);
            }
            return rows;
        }
        var baseline=await ReadAsync(LibraryRepository.GenerationMetadataDiscoverySql,false);
        var actual=await ReadAsync(BuildWindowSql(),true);
        Require(actual.Count>0,"exact projection sentinel present");
        var sentinel=actual[^1];
        long last=baseline.Count==0?after:Convert.ToInt64(baseline[^1][0], System.Globalization.CultureInfo.InvariantCulture);
        Require(Convert.ToInt64(sentinel[10], System.Globalization.CultureInfo.InvariantCulture)==1&&Convert.ToInt64(sentinel[0], System.Globalization.CultureInfo.InvariantCulture)==last&&
            Convert.ToInt64(sentinel[9], System.Globalization.CultureInfo.InvariantCulture)==baseline.Count,"exact projection sentinel matches global page");
        var expected=baseline.Where(row=>Convert.ToInt64(row[1], System.Globalization.CultureInfo.InvariantCulture)==scope).ToArray();
        Require(actual.Count-1==expected.Length,"exact projection active count");
        for(int i=0;i<expected.Length;i++)
            Require(Convert.ToInt64(actual[i][10], System.Globalization.CultureInfo.InvariantCulture)==0&&actual[i].Take(10).SequenceEqual(expected[i]),
                "exact projection cell equality");
        return(last,baseline.Count<limit||last==horizon);
    }

    private static async Task<(long Count,long IdSum,ulong Digest)> MeasureWindowAsync(
        LibraryDatabase db,Process process,string dbPath,long libraryId,long horizon,long startAfter,
        int expected,int expectedVisited,string mode,CancellationToken token)
    {
        string sql=BuildWindowSql();
        const int limit=128;
        void Bind(Microsoft.Data.Sqlite.SqliteCommand command,long after)
        {
            command.Parameters.AddWithValue("$after",after);
            command.Parameters.AddWithValue("$through",horizon);
            command.Parameters.AddWithValue("$limit",limit);
            command.Parameters.AddWithValue("$contract",GenerationMetadataVersions.ContractVersion);
            command.Parameters.AddWithValue("$parser",GenerationMetadataVersions.ParserVersion);
            command.Parameters.AddWithValue("$library",libraryId);
        }
        await using(var connection=await db.OpenConnectionAsync(token))
        await using(var command=connection.CreateCommand())
        {
            command.CommandText="EXPLAIN QUERY PLAN "+sql;
            Bind(command,startAfter);
            await using var reader=await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                Console.WriteLine($"[metadata-827-window-plan] mode={mode} {reader.GetString(3)}");
        }
        var resources=new Resources(process,dbPath);
        var wall=Stopwatch.StartNew();
        long afterId=startAfter,visited=0,matched=0,pages=0,sum=0;
        ulong digest=14695981039346656037UL;
        while(afterId<horizon)
        {
            long last=afterId,windowEnd=afterId;
            int rows=0,windowCount=-1;
            await using(var connection=await db.OpenConnectionAsync(token))
            await using(var command=connection.CreateCommand())
            {
                command.CommandText=sql;
                Bind(command,afterId);
                await using var reader=await command.ExecuteReaderAsync(token);
                while(await reader.ReadAsync(token))
                {
                    if(reader.GetInt32(10)==1)
                    {
                        Require(windowCount==-1,"one sentinel");
                        windowEnd=reader.GetInt64(0);
                        windowCount=reader.GetInt32(9);
                        continue;
                    }
                    long id=reader.GetInt64(0);
                    Require(windowCount==-1&&id>last&&id<=horizon&&reader.GetInt64(1)==libraryId,
                        "window active rows ordered before sentinel");
                    last=id;rows++;matched++;sum+=id;
                    digest=unchecked((digest^(ulong)id)*1099511628211UL);
                    digest=unchecked((digest^(ulong)reader.GetInt32(9))*1099511628211UL);
                    digest=unchecked((digest^(reader.IsDBNull(7)?0UL:1UL))*1099511628211UL);
                    digest=unchecked((digest^(ulong)reader.GetInt64(8))*1099511628211UL);
                }
            }
            Require(windowCount>=0&&windowCount<=limit&&rows<=windowCount&&
                windowEnd>=last&&windowEnd<=horizon&&
                (windowCount==0?windowEnd==afterId:windowEnd>afterId),"window sentinel bounds");
            visited+=windowCount;pages++;afterId=windowEnd;
            if(pages%32==0)resources.Sample();
            if(windowCount<limit)break;
        }
        wall.Stop();resources.Print("827_"+mode,wall.Elapsed.TotalMilliseconds);
        Require(matched==expected&&visited==expectedVisited,"window exact counts");
        Console.WriteLine($"[metadata-827-window] mode={mode} window_rows={visited} matched={matched} sentinels={pages} wall_ms={wall.Elapsed.TotalMilliseconds:F3} id_sum={sum} digest={digest} physical_rows_examined=unknown");
        return(matched,sum,digest);
    }

    // Real repository transactions, including its existing search-dirty and
    // source-revision handling. Files do not exist; this measures catalog
    // maintenance only, not filesystem scans or generation payload commits.
    // File reuse/free pages and runner I/O remain potential order effects.
    private static async Task MeasureWritesAsync(LibraryDatabase db, LibraryRepository repo,
        Process process, string dbPath, long libraryId, int originalCount, int count,
        DateTimeOffset stamp, string mode, CancellationToken token)
    {
        const int batchSize = 128;
        var samples = new List<double>((count+batchSize-1)/batchSize);
        Require(await repo.CountAssetsAsync(libraryId,token)==originalCount,"write fixture empty");
        foreach (string phase in new[] {"insert","update","delete"})
        {
            await db.CheckpointAsync(token);
            samples.Clear();
            var resources = new Resources(process,dbPath);
            var wall = Stopwatch.StartNew();
            for(int start=0;start<count;start+=batchSize)
            {
                token.ThrowIfCancellationRequested();
                int size=Math.Min(batchSize,count-start);
                var paths=new List<string>(size);
                var batch=new List<AssetUpsert>(size);
                for(int i=start;i<start+size;i++)
                {
                    string path=$"scope-write-{i:D6}.png";
                    paths.Add(path);
                    if(phase!="delete")
                        batch.Add(new AssetUpsert(path,phase=="update"?1025:1024,
                            phase=="update"?stamp.AddSeconds(1):stamp));
                }
                long begun=Stopwatch.GetTimestamp();
                int affected=phase=="delete"
                    ? await repo.RemoveAssetsAsync(libraryId,paths,token)
                    : await repo.UpsertAssetsAsync(libraryId,batch,token);
                samples.Add(Stopwatch.GetElapsedTime(begun).TotalMilliseconds);
                Require(affected==size,"write batch affected count");
                if(samples.Count%16==0)resources.Sample();
            }
            wall.Stop();
            resources.Print("827_index_writes_"+mode+"_"+phase,wall.Elapsed.TotalMilliseconds);
            Require(await repo.CountAssetsAsync(libraryId,token)==
                originalCount+(phase=="delete"?0:count),"write phase catalog count");
            if(phase!="delete")
            {
                var first=await repo.GetAssetAsync(libraryId,"scope-write-000000.png",token);
                Require(first is not null && first.FileSize==(phase=="update"?1025:1024) &&
                    first.SourceRevision==(phase=="update"?2:1),"write phase revision and size");
            }
            samples.Sort();
            double Quantile(double p)=>samples[Math.Max(0,(int)Math.Ceiling(samples.Count*p)-1)];
            long checkpointStarted=Stopwatch.GetTimestamp();
            await db.CheckpointAsync(token);
            Console.WriteLine($"[metadata-827-index-writes] mode={mode} phase={phase} count={count} batches={samples.Count} wall_ms={wall.Elapsed.TotalMilliseconds:F3} p50_ms={Quantile(.50):F3} p95_ms={Quantile(.95):F3} p99_ms={Quantile(.99):F3} max_ms={samples[^1]:F3} checkpoint_ms={Stopwatch.GetElapsedTime(checkpointStarted).TotalMilliseconds:F3}");
        }
    }

    private static async Task<(long Count,long IdSum,ulong Digest)> MeasureAsync(
        LibraryDatabase db,Process process,string dbPath,long libraryId,long horizon,
        int expected,int expectedReturned,bool scoped,string mode,CancellationToken token,long startAfter=0)
    {
        string sql=scoped?ScopedSql:LibraryRepository.GenerationMetadataDiscoverySql;
        const int limit=128;
        void Bind(Microsoft.Data.Sqlite.SqliteCommand command,long after)
        {
            command.Parameters.AddWithValue("$after",after);
            command.Parameters.AddWithValue("$through",horizon);
            command.Parameters.AddWithValue("$limit",limit);
            command.Parameters.AddWithValue("$contract",GenerationMetadataVersions.ContractVersion);
            command.Parameters.AddWithValue("$parser",GenerationMetadataVersions.ParserVersion);
            if(scoped)command.Parameters.AddWithValue("$library",libraryId);
        }
        await using(var connection=await db.OpenConnectionAsync(token))
        await using(var command=connection.CreateCommand())
        {
            command.CommandText="EXPLAIN QUERY PLAN "+sql;
            Bind(command,0);
            await using var reader=await command.ExecuteReaderAsync(token);
            while(await reader.ReadAsync(token))
                Console.WriteLine($"[metadata-827-plan] mode={mode} {reader.GetString(3)}");
        }
        var resources=new Resources(process,dbPath);
        var wall=Stopwatch.StartNew();
        long afterId=startAfter,returned=0,matched=0,pages=0,sum=0;
        ulong digest=14695981039346656037UL;
        while(afterId<horizon)
        {
            int rows=0;
            await using(var connection=await db.OpenConnectionAsync(token))
            await using(var command=connection.CreateCommand())
            {
                command.CommandText=sql;
                Bind(command,afterId);
                await using var reader=await command.ExecuteReaderAsync(token);
                while(await reader.ReadAsync(token))
                {
                    long id=reader.GetInt64(0);
                    Require(id>afterId && id<=horizon,"strict cursor");
                    afterId=id;rows++;returned++;
                    if(reader.GetInt64(1)!=libraryId)
                    {
                        Require(!scoped,"scoped returned foreign row");
                        continue;
                    }
                    matched++;sum+=id;
                    // Rolling ordered checksum of ID, exact cache state and
                    // identity presence; no payload or full catalog retained.
                    digest=unchecked((digest^(ulong)id)*1099511628211UL);
                    digest=unchecked((digest^(ulong)reader.GetInt32(9))*1099511628211UL);
                    digest=unchecked((digest^(reader.IsDBNull(7)?0UL:1UL))*1099511628211UL);
                    digest=unchecked((digest^(ulong)reader.GetInt64(8))*1099511628211UL);
                }
            }
            pages++;
            Require(rows<=limit,"returned page bound");
            if(pages%32==0)resources.Sample();
            if(rows<limit)break;
        }
        wall.Stop();
        resources.Print("827_"+mode,wall.Elapsed.TotalMilliseconds);
        Require(matched==expected&&returned==expectedReturned,"scope counts");
        Console.WriteLine($"[metadata-827-scope] mode={mode} returned={returned} matched={matched} pages={pages} wall_ms={wall.Elapsed.TotalMilliseconds:F3} id_sum={sum} digest={digest} sql_rows_examined=unknown");
        return(matched,sum,digest);
    }
    private static void Require(bool ok,string detail)
    {if(!ok)throw new InvalidOperationException("Scoped discovery #827: "+detail);}
}
