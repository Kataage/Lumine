using System.Diagnostics;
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

        // Test-only DDL on disposable fixture, never a production migration.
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
        Console.WriteLine($"[metadata-827-scope] PASS dense={count} small={smallCount} total={count+smallCount} exact_rows_and_states=true candidate_removed=true");
    }

    private static async Task<(long Count,long IdSum,ulong Digest)> MeasureAsync(
        LibraryDatabase db,Process process,string dbPath,long libraryId,long horizon,
        int expected,int expectedReturned,bool scoped,string mode,CancellationToken token)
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
        long afterId=0,returned=0,matched=0,pages=0,sum=0;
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
