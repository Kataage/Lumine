using System.Diagnostics;
using System.Globalization;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Reuse the real #831 parser-backed catalog, actual compact projection,
    // and independent decoded-document oracle computed before publication.
    // Diagnostic timings are not physical UI latency or a relaxed Core gate.
    private static async Task CompareSavedSearchesAsync(LibraryDatabase db, LibraryRepository repo,
        Process process, string dbPath, long libraryId, int count,
        (string Name, GenerationSearchQuery Q)[] cases, HashSet<long>[] expected,
        CancellationToken token)
    {
        static void Check(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("835 smart benchmark: " + detail);
        }
        static double Median(double[] samples) => samples.Order().ElementAt(samples.Length / 2);
        static void Timing(string phase, double[] page, double[] counts, int matches) =>
            Console.WriteLine($"[smart-835-timing] phase={phase} matches={matches} trials={page.Length} page64_median_ms={Median(page):F3} page64_max_ms={page.Max():F3} count_median_ms={Median(counts):F3} count_max_ms={counts.Max():F3} page64_samples_ms={string.Join(",",page.Select(v=>v.ToString("F3",CultureInfo.InvariantCulture)))} count_samples_ms={string.Join(",",counts.Select(v=>v.ToString("F3",CultureInfo.InvariantCulture)))}");

        var ordinary = new AssetQuery();
        var ordered = (await repo.GetOrderedAssetIdsAsync(libraryId,ordinary,token)).ToArray();
        Check(ordered.Length==count,"catalog size");
        int completed=0;
        await db.CheckpointAsync(token);
        long dbBefore=new FileInfo(dbPath).Length;
        var overall=Stopwatch.StartNew();
        var resources=new Resources(process,dbPath);
        async Task<(long Id, SavedSearchScope Scope)> Create(string name, AssetQuery basis)
        {
            var result=await repo.CreateSavedSearchAsync(libraryId,name,basis,token);
            Check(result.Status==SavedSearchWriteStatus.Applied,"create "+name);
            long id=result.Id!.Value;
            return (id,(await repo.OpenSavedSearchScopeAsync(libraryId,id,token))!);
        }

        // Two public API routes, alternated within each trial to reduce
        // same-runner cache/order bias; independently validate each result.
        async Task CompareApis(string name, AssetQuery direct, AssetQuery scoped,
            long[] directExpected,long[] scopedExpected)
        {
            var queries=new[]{direct,scoped};
            var wants=new[]{directExpected,scopedExpected};
            var pages=new[]{new double[3],new double[3]};
            var counts=new[]{new double[3],new double[3]};
            for(int trial=0;trial<3;trial++)
            for(int arm=0;arm<2;arm++)
            {
                int route=(trial+arm)%2;
                long start=Stopwatch.GetTimestamp();
                var page=await repo.GetAssetPageAsync(libraryId,queries[route],64,cancellationToken:token);
                pages[route][trial]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Check(page.Items.Select(x=>x.Id).SequenceEqual(wants[route].Take(64)),name+" first64");
                start=Stopwatch.GetTimestamp();
                long total=await repo.CountAssetsAsync(libraryId,queries[route],token);
                counts[route][trial]=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                Check(total==wants[route].Length,name+" count");
                resources.Sample();
            }
            Timing(name+"_direct",pages[0],counts[0],directExpected.Length);
            Timing(name+"_scope",pages[1],counts[1],scopedExpected.Length);
        }

        async Task VerifyOrderAndPages(string name, AssetQuery query, long[] wanted)
        {
            long tick=Stopwatch.GetTimestamp();
            var ids=await repo.GetOrderedAssetIdsAsync(libraryId,query,token);
            double orderedMs=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            Check(ids.SequenceEqual(wanted),name+" complete ordered IDs");
            var first=await repo.GetAssetPageAsync(libraryId,query,64,cancellationToken:token);
            Check(first.Items.Select(x=>x.Id).SequenceEqual(wanted.Take(64)),name+" first keyset");
            if(first.NextCursor is { } cursor)
            {
                var second=await repo.GetAssetPageAsync(libraryId,query,64,cursor,token);
                Check(second.Items.Select(x=>x.Id).SequenceEqual(wanted.Skip(64).Take(64)),name+" second keyset");
            }
            else Check(wanted.Length<=64,name+" missing cursor");
            var wantedSet=wanted.ToHashSet();
            var tracked=wanted.Take(2).Concat(wanted.Skip(Math.Max(0,wanted.Length-2)))
                .Concat(ordered.Where(x=>!wantedSet.Contains(x)).Take(1)).Distinct().ToArray();
            tick=Stopwatch.GetTimestamp();
            var ranks=await repo.GetAssetIndicesAsync(libraryId,query,tracked,token);
            double rankMs=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            foreach(long id in tracked)
            {
                int index=Array.IndexOf(wanted,id);
                Check(index<0?!ranks.ContainsKey(id):ranks.TryGetValue(id,out long rank)&&rank==index,
                    name+" tracked rank");
            }
            Console.WriteLine($"[smart-835-parity] phase={name} matches={wanted.Length} ordered_ms={orderedMs:F3} tracked_rank_ms={rankMs:F3} tracked={tracked.Length}");
            resources.Sample();
        }

        // Compare unanchored CASE/EXISTS with the selected candidate+CASE
        // route on the same runner. Planner cost is logged separately.
        // ID-only first64 is separate from the full AssetInfo API above.
        async Task CompareOverrideRoutes(string name, AssetQuery query, long[] wanted)
        {
            IReadOnlyList<GenerationSearchTerm>? anchors;
            long planStart=Stopwatch.GetTimestamp();
            await using(var planConnection=await db.OpenConnectionAsync(token))
                anchors=await LibraryRepository.ChooseSavedSearchExecutionAnchorsAsync(planConnection,libraryId,query.SavedSearch!,token);
            double plannerMs=Stopwatch.GetElapsedTime(planStart).TotalMilliseconds;
            Console.WriteLine($"[smart-835-anchor-choice] phase={name} anchors={anchors?.Count??0} planner_ms={plannerMs:F3}");
            int oldRoutes=anchors is null?2:3;
            bool directBasis=!query.SavedSearch!.HasPhysicalOverrides;
            int routes=oldRoutes+(directBasis?1:0);
            var pages=Enumerable.Range(0,routes).Select(_=>new double[3]).ToArray();
            var counts=Enumerable.Range(0,routes).Select(_=>new double[3]).ToArray();
            for(int trial=0;trial<3;trial++)
            for(int arm=0;arm<routes;arm++)
            {
                int route=(trial+arm)%routes;
                await using var c=await db.OpenConnectionAsync(token);
                using var cmd=c.CreateCommand();
                string where=LibraryRepository.BuildQueryPredicate(cmd,libraryId,query,null,
                    separateSavedSearchOverrides:route==1,
                    savedSearchAnchors:route==2||route==oldRoutes?anchors:null,
                    forceSavedSearchCase:route<oldRoutes);
                const string joins=" FROM assets a LEFT JOIN asset_user_metadata um ON um.asset_id=a.id WHERE ";
                string pageSql="SELECT a.id"+joins+where+" ORDER BY "+LibraryRepository.GetOrderBy(query.SortOrder)+" LIMIT 64;";
                if(trial==0)
                {
                    cmd.CommandText="EXPLAIN QUERY PLAN "+pageSql;
                    using var reader=cmd.ExecuteReader();
                    var plan=new List<string>();
                    while(reader.Read())plan.Add(reader.GetString(3));
                    Console.WriteLine("[smart-835-plan] "+name+" route="+route+" "+string.Join(" | ",plan));
                }
                cmd.CommandText=pageSql;
                long tick=Stopwatch.GetTimestamp();
                var ids=new List<long>();
                await using(var reader=await cmd.ExecuteReaderAsync(token))
                    while(await reader.ReadAsync(token))
                    { token.ThrowIfCancellationRequested(); ids.Add(reader.GetInt64(0)); }
                pages[route][trial]=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                Check(ids.SequenceEqual(wanted.Take(64)),name+" route page");
                cmd.CommandText="SELECT count(*)"+joins+where+";";
                tick=Stopwatch.GetTimestamp();
                long total=Convert.ToInt64(await cmd.ExecuteScalarAsync(token),CultureInfo.InvariantCulture);
                counts[route][trial]=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                Check(total==wanted.Length,name+" route count");
                resources.Sample();
            }
            Timing(name+"_case_id_only",pages[0],counts[0],wanted.Length);
            Timing(name+"_exists_id_only",pages[1],counts[1],wanted.Length);
            if(oldRoutes==3)Timing(name+"_candidate_case_id_only",pages[2],counts[2],wanted.Length);
            if(directBasis)Timing(name+"_direct_basis_id_only",pages[oldRoutes],counts[oldRoutes],wanted.Length);
        }

        // Same catalog with no definition, and unrestricted saved definition.
        var all=await Create("835 all",ordinary);
        var allQuery=ordinary with {SavedSearch=all.Scope};
        await CompareApis("all_empty_override",ordinary,allQuery,ordered,ordered);
        await VerifyOrderAndPages("all_empty_override",allQuery,ordered);
        await CompareOverrideRoutes("all_empty_override",allQuery,ordered);
        completed++;
        foreach(string name in new[]{"dense","rare_text","absent_text","unique_seed","not","or"})
        {
            token.ThrowIfCancellationRequested();
            int index=Array.FindIndex(cases,x=>x.Name==name);
            var basis=new AssetQuery{Generation=cases[index].Q};
            var original=expected[index];
            var directExpected=ordered.Where(original.Contains).ToArray();
            var folder=await Create("835 "+name,basis);
            var scoped=ordinary with {SavedSearch=folder.Scope};
            await CompareApis(name+"_no_override",basis,scoped,directExpected,directExpected);
            if(name is "rare_text" or "absent_text" or "unique_seed")
                await VerifyOrderAndPages(name+"_no_override",scoped,directExpected);
            await CompareOverrideRoutes(name+"_no_override",scoped,directExpected);
            // 256 exceptions normally, up to 4096 for the dense case.
            // Select disjoint exact IDs from the independent expected set.
            int budget=name=="dense"?Math.Min(count,4096):256;
            var excluded=ordered.Where(original.Contains).Take(budget/2).ToArray();
            var included=ordered.Where(x=>!original.Contains(x)).Take(budget-excluded.Length).ToArray();
            var dispositions=excluded.Select(x=>(Id:x,Disposition:SavedSearchDisposition.Exclude))
                .Concat(included.Select(x=>(Id:x,Disposition:SavedSearchDisposition.Include))).ToArray();
            long revision=folder.Scope.Summary.Revision;
            var mutationMs=new List<double>();
            for(int start=0;start<dispositions.Length;start+=LibraryRepository.MaxSavedSearchOverrideBatch)
            {
                var slice=dispositions.Skip(start).Take(LibraryRepository.MaxSavedSearchOverrideBatch).ToArray();
                var byId=(await repo.GetAssetsByIdsAsync(libraryId,slice.Select(x=>x.Id).ToArray(),token))
                    .ToDictionary(x=>x.Id);
                var edits=slice.Select(x=>new SavedSearchOverrideChange(x.Id,byId[x.Id].SourceRevision,x.Disposition)).ToArray();
                long tick=Stopwatch.GetTimestamp();
                var applied=await repo.SetSavedSearchOverridesAsync(libraryId,folder.Id,revision,edits,token);
                mutationMs.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                Check(applied.Status==SavedSearchWriteStatus.Applied&&applied.Revision==revision+1,name+" override write");
                revision=applied.Revision!.Value;
            }
            Check(dispositions.Length>0,name+" exception fixture");
            Check(await repo.CountAssetsAsync(libraryId,scoped,token)==0,name+" stale scope");
            scoped=scoped with {SavedSearch=(await repo.OpenSavedSearchScopeAsync(libraryId,folder.Id,token))!};
            var membership=new HashSet<long>(original);
            membership.ExceptWith(excluded);membership.UnionWith(included);
            var wanted=ordered.Where(membership.Contains).ToArray();
            Console.WriteLine($"[smart-835-overrides-bench] phase={name} includes={included.Length} excludes={excluded.Length} batches={mutationMs.Count} batch_median_ms={Median(mutationMs.ToArray()):F3} batch_max_ms={mutationMs.Max():F3}");
            // Direct baseline retains original membership; scope is tested
            // against its independently modified expected set, not baseline count.
            await CompareApis(name+"_override",basis,scoped,directExpected,wanted);
            await VerifyOrderAndPages(name+"_override",scoped,wanted);
            await CompareOverrideRoutes(name+"_override",scoped,wanted);
            var outer=new AssetQuery(Favorite:true,RequiredTags:["831-fixture"],SortOrder:AssetSortOrder.FileNameAscending);
            var outerIds=(await repo.GetOrderedAssetIdsAsync(libraryId,outer,token)).Where(membership.Contains).ToArray();
            await VerifyOrderAndPages(name+"_outer",outer with {SavedSearch=scoped.SavedSearch},outerIds);
            Check(await repo.CountAssetsAsync(libraryId,outer with {SavedSearch=scoped.SavedSearch},token)==outerIds.Length,
                name+" outer count");
            completed++;
        }
        // Scope cancellation/retry with deterministic pre-cancel plus
        // scheduled cancellation race on an absent typed basis without overrides.
        var cancelFolder=await Create("835 cancel",new AssetQuery{Generation=cases.Single(x=>x.Name=="absent_text").Q});
        var cancelQuery=ordinary with {SavedSearch=cancelFolder.Scope};
        using(var pre=CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            pre.Cancel();
            try {await repo.CountAssetsAsync(libraryId,cancelQuery,pre.Token);throw new InvalidOperationException("835 pre-cancel accepted");}
            catch(OperationCanceledException) when(!token.IsCancellationRequested){}
        }
        int canceled=0,finished=0;
        var cancelMs=new List<double>();
        for(int i=0;i<8;i++)
        {
            using var request=CancellationTokenSource.CreateLinkedTokenSource(token);
            long tick=Stopwatch.GetTimestamp();
            var pending=repo.CountAssetsAsync(libraryId,cancelQuery,request.Token);
            request.CancelAfter(2);
            try{Check(await pending==0,"cancel race exact");finished++;}
            catch(OperationCanceledException) when(request.IsCancellationRequested&&!token.IsCancellationRequested)
            {canceled++;cancelMs.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);}
            Check(await repo.CountAssetsAsync(libraryId,cancelQuery,token)==0,"cancel retry");
        }
        Console.WriteLine($"[smart-835-cancel] requests=8 canceled={canceled} finished={finished} retry_exact=8 max_cancel_wall_ms={(cancelMs.Count==0?0:cancelMs.Max()):F3}");
        await db.CheckpointAsync(token);
        long dbAfter=new FileInfo(dbPath).Length;
        resources.Print("835_saved_search_api_and_route_trials",overall.Elapsed.TotalMilliseconds);
        await using(var c=await db.OpenConnectionAsync(token))
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="SELECT (SELECT count(*) FROM saved_search),(SELECT count(*) FROM saved_search_override);";
            using var reader=cmd.ExecuteReader();
            Check(reader.Read()&&reader.GetInt64(0)==8,"definition count");
            Console.WriteLine($"[smart-835-storage] db_before={dbBefore} db_after={dbAfter} growth={dbAfter-dbBefore} definitions={reader.GetInt64(0)} overrides={reader.GetInt64(1)}");
        }
        Check(completed==7,"all cases completed");
        Console.WriteLine($"[smart-835-benchmark-suite] PASS count={count} cases={completed} exact_order_page_count_rank=true");
    }
}
