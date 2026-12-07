using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Test catalog only: exact immutable cache snapshot already decoded and
    // compared above. Copy the diagnostic compact layout into the same DB.
    // Never use this bulk snapshot path as production deferred publication.
    private static async Task CompareGuardedCatalogAsync(LibraryDatabase db,LibraryRepository repo,Process process,
        string compactPath,long libraryId,int count,long horizon,Func<int,string> relative,
        (string Name,Query Q)[] queries,List<long>[] expected,CancellationToken token)
    {
        using var c=await db.OpenConnectionAsync(token);
        CreateProjection(c,compact:true);CreateStamp(c);
        Execute(c,null,"ATTACH DATABASE $p0 AS snapshot;",compactPath);
        using(var tx=c.BeginTransaction(deferred:true))
        {
            // This measured corpus has 101 distinct terms. No managed text map.
            Execute(c,tx,"INSERT INTO search_term SELECT * FROM snapshot.search_term;");
            tx.Commit();
        }
        for(long after=0;after<horizon;)
        {
            token.ThrowIfCancellationRequested();long through=Math.Min(horizon,after+128);
            using var tx=c.BeginTransaction(deferred:true);
            Execute(c,tx,"INSERT INTO search_doc SELECT * FROM snapshot.search_doc WHERE asset_id>$p0 AND asset_id<=$p1;",after,through);
            Execute(c,tx,"INSERT INTO search_stage SELECT * FROM snapshot.search_stage WHERE asset_id>$p0 AND asset_id<=$p1;",after,through);
            Execute(c,tx,"INSERT INTO compact_value SELECT * FROM snapshot.compact_value WHERE asset_id>$p0 AND asset_id<=$p1;",after,through);
            Execute(c,tx,"""
                INSERT INTO search_stamp
                SELECT g.asset_id,a.library_id,g.source_revision,g.source_size,g.source_modified_utc_ticks,g.source_identity,g.contract_version,g.parser_version,g.cache_revision
                FROM asset_generation_metadata g JOIN assets a ON a.id=g.asset_id JOIN search_doc d ON d.asset_id=g.asset_id
                WHERE g.asset_id>$p0 AND g.asset_id<=$p1 AND a.library_id=$p2
                  AND a.source_revision=g.source_revision AND a.file_size=g.source_size AND a.modified_at_utc_ticks=g.source_modified_utc_ticks
                  AND g.contract_version=$p3 AND g.parser_version=$p4;
                """,after,through,libraryId,GenerationMetadataVersions.ContractVersion,GenerationMetadataVersions.ParserVersion);
            tx.Commit();after=through;
        }
        Execute(c,null,"DETACH DATABASE snapshot;");
        long Scalar(string sql)
        {using var cmd=c.CreateCommand();cmd.CommandText=sql;return Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);}
        if(Scalar("SELECT count(*) FROM search_stamp p WHERE "+CurrentEnvelopeSql)!=count)
            throw new InvalidOperationException("829 guarded snapshot coverage");
        var coordinator=new GenerationMetadataCoordinator(repo);
        var selected=new List<(string Relative,GenerationMetadataCacheEntry Entry)>(128);
        for(int i=0;i<count&&selected.Count<128;i++)
        {
            token.ThrowIfCancellationRequested();
            string rel=relative(i);
            var result=await coordinator.LoadAsync(libraryId,rel,token);
            var doc=result.Document;
            if(doc is null||result.Status!=GenerationMetadataLoadStatus.Cached||result.MetadataBytesRead!=0)
                throw new InvalidOperationException("829 guarded actual cache");
            if(!doc.Stages.Any(s=>s.Prompts.Any(p=>p.Role=="positive"&&p.CharacterIndex is null)))continue;
            var entry=await repo.GetDiscoveredGenerationMetadataEntryAsync(doc.Source,rel,token)??throw new InvalidOperationException();
            selected.Add((rel,entry));
            await repo.SetUserMetadataAsync(libraryId,doc.Source.AssetId,
                new(Rating:4,Favorite:true,Tags:["benchmark-829"]),token);
        }
        if(selected.Count!=128)throw new InvalidOperationException("829 update selection");
        // Verify current guard and ordinary filters at all corpus scales.
        foreach(var catalog in new AssetQuery[]{new(),new(RequiredTags:["benchmark-829"],MinRating:4,Favorite:true,SortOrder:AssetSortOrder.RatingHighest)})
        {
            var ordinary=await repo.GetOrderedAssetIdsAsync(libraryId,catalog,token);
            foreach(string name in new[]{"seed_model","japanese2","text_nohit"})
            {
                int i=Array.FindIndex(queries,q=>q.Name==name);
                var set=expected[i].ToHashSet();
                var oracle=ordinary.Where(set.Contains).ToArray();
                foreach(var mode in new[]{SearchPlan.Correlated,SearchPlan.ValueCandidates})
                {
                    var pageTimes=new double[3];var countTimes=new double[3];
                    for(int trial=0;trial<3;trial++)
                    {
                        using(var cmd=BuildCombinedCommand(c,libraryId,catalog,queries[i].Q,mode,limit:64))
                        {
                            long began=Stopwatch.GetTimestamp();int n=0;
                            using(var reader=cmd.ExecuteReader())
                                while(reader.Read())
                                {
                                    if(n>=Math.Min(64,oracle.Length)||reader.GetInt64(0)!=oracle[n++])throw new InvalidOperationException("829 guarded page parity");
                                }
                            pageTimes[trial]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                            if(n!=Math.Min(64,oracle.Length))throw new InvalidOperationException("829 guarded page count");
                        }
                        using(var cmd=BuildCombinedCommand(c,libraryId,catalog,queries[i].Q,mode,count:true))
                        {
                            long began=Stopwatch.GetTimestamp();
                            long n=Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);
                            countTimes[trial]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                            if(n!=oracle.Length)throw new InvalidOperationException("829 guarded count parity");
                        }
                    }
                    Array.Sort(pageTimes);Array.Sort(countTimes);
                    Console.WriteLine($"[metadata-829-guarded-query] count={count} filter={(catalog.Favorite==true?"selective":"all")} query={name} mode={mode} matches={oracle.Length} page64_p50_ms={pageTimes[1]:F3} count_p50_ms={countTimes[1]:F3} exact=true");
                }
            }
        }
        var noop=new double[128];
        for(int i=0;i<selected.Count;i++)
        {
            long began=Stopwatch.GetTimestamp();
            if(PublishCurrent(c,selected[i].Entry,token,compact:true)!=PublishOutcome.Unchanged)
                throw new InvalidOperationException("829 guarded no-op");
            noop[i]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
        }
        async Task<(double[] Times,int Overlap)> ReadPagesAsync(Func<bool> writing)
        {
            var samples=new double[64];int overlaps=0;
            for(int i=0;i<samples.Length;i++)
            {
                token.ThrowIfCancellationRequested();
                bool before=writing();long began=Stopwatch.GetTimestamp();
                var page=await repo.GetAssetPageAsync(libraryId,64,cancellationToken:token);
                samples[i]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                if(page.Items.Count!=64)throw new InvalidOperationException("829 foreground page");
                if(before&&writing())overlaps++;
                await Task.Delay(5,token);
            }
            return(samples,overlaps);
        }
        static string Stats(double[] values)
        {
            Array.Sort(values);
            double P(double p)=>values[Math.Clamp((int)Math.Ceiling(p*values.Length)-1,0,values.Length-1)];
            return $"n={values.Length} p50_ms={P(.5):F3} p95_ms={P(.95):F3} max_ms={values[^1]:F3}";
        }
        var idle=await ReadPagesAsync(()=>false);
        int writing=0;
        var resources=new Resources(process,Path.Combine(Path.GetDirectoryName(compactPath)!,"catalog","library.db"));
        var refresh=new double[128];var publish=new double[128];
        var wall=Stopwatch.StartNew();
        var foreground=Task.Run(()=>ReadPagesAsync(()=>Volatile.Read(ref writing)!=0),token);
        const string marker="829-live-update-marker";
        var changedIds=new List<long>();
        try
        {
            Volatile.Write(ref writing,1);
            for(int i=0;i<selected.Count;i++)
            {
                token.ThrowIfCancellationRequested();
                var (rel,entry)=selected[i];var old=entry.Document;
                // Synthetic changed projection in disposable fixture cache;
                // original source bytes are not edited. Restore below.
                var changed=old with {Stages=old.Stages.Select(s=>s with {Prompts=s.Prompts.Select(p=>
                    p.Role=="positive"&&p.CharacterIndex is null?p with {Text=p.Text+" "+marker}:p).ToArray()}).ToArray()};
                long began=Stopwatch.GetTimestamp();
                if(!await repo.RefreshDiscoveredGenerationMetadataAsync(changed,rel,entry.CacheRevision,token))
                    throw new InvalidOperationException("829 guarded refresh");
                var current=await repo.GetDiscoveredGenerationMetadataEntryAsync(old.Source,rel,token)??throw new InvalidOperationException();
                refresh[i]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                began=Stopwatch.GetTimestamp();
                if(PublishCurrent(c,current,token,compact:true)!=PublishOutcome.Published)throw new InvalidOperationException("829 guarded replace");
                publish[i]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                changedIds.Add(old.Source.AssetId);
                if(i%8==0)resources.Sample();
            }
        }
        finally{Volatile.Write(ref writing,0);await foreground;}
        wall.Stop();resources.Print("829_guarded_update",wall.Elapsed.TotalMilliseconds);
        var pressure=await foreground;
        var markerQuery=new Query([[new(Field.Positive,marker,Match.Contains)]]);
        void CheckMarker(IEnumerable<long> expectedIds)
        {
            using var cmd=BuildSearchCommand(c,markerQuery,plan:SearchPlan.ValueCandidates,currentLibrary:libraryId,compact:true);
            using var reader=cmd.ExecuteReader();var ids=new List<long>();
            while(reader.Read())ids.Add(reader.GetInt64(0));
            if(!ids.SequenceEqual(expectedIds.Order()))throw new InvalidOperationException("829 changed marker parity");
        }
        CheckMarker(changedIds);
        foreach(var (rel,entry) in selected)
        {
            token.ThrowIfCancellationRequested();
            var current=await repo.GetDiscoveredGenerationMetadataEntryAsync(entry.Document.Source,rel,token)??throw new InvalidOperationException();
            if(!await repo.RefreshDiscoveredGenerationMetadataAsync(entry.Document,rel,current.CacheRevision,token))
                throw new InvalidOperationException("829 restore cache");
            var restored=await repo.GetDiscoveredGenerationMetadataEntryAsync(entry.Document.Source,rel,token)??throw new InvalidOperationException();
            if(PublishCurrent(c,restored,token,compact:true)!=PublishOutcome.Published)throw new InvalidOperationException("829 restore projection");
        }
        CheckMarker(Array.Empty<long>());
        long termHorizon=Scalar("SELECT max(id) FROM search_term");long cursor=0;int removed=0;
        while(cursor<termHorizon)
        {
            var page=CollectTerms(c,cursor,termHorizon,128,token);
            if(page.Next<=cursor)throw new InvalidOperationException("829 collection stalled");
            cursor=page.Next;removed+=page.Deleted;
        }
        if(Scalar("SELECT count(*) FROM search_term WHERE instr(value,'829-live-update-marker')>0")!=0)
            throw new InvalidOperationException("829 marker collection");
        Console.WriteLine("[metadata-829-guarded-update] noop "+Stats(noop));
        Console.WriteLine("[metadata-829-guarded-update] cache_refresh_readback "+Stats(refresh));
        Console.WriteLine("[metadata-829-guarded-update] projection_replace "+Stats(publish));
        Console.WriteLine("[metadata-829-guarded-update] idle_page64 "+Stats(idle.Times));
        Console.WriteLine("[metadata-829-guarded-update] pressure_page64 "+Stats(pressure.Times)+" overlaps="+pressure.Overlap);
        Console.WriteLine($"[metadata-829-guarded] PASS count={count} changed=128 restored=128 noop=128 orphan_terms_removed={removed}; synthetic cache edits only");
    }
}
