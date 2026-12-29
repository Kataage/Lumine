using System.Diagnostics;
using System.Globalization;
using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Actual product APIs and persisted projection tables in the same DB.
    // Oracle is the pre-existing independent decoded-document evaluator.
    internal static async Task CompareProductAsync(LibraryRepository repo,LibraryDatabase db,Process process,
        string dbPath,long libraryId,int count,Func<int,string> relative,CancellationToken token)
    {
        void Require(bool ok,string detail){if(!ok)throw new InvalidOperationException("831 product "+detail);}
        void Report(string name,List<double> samples)
        {
            if(samples.Count==0)return;
            var sorted=samples.Order().ToArray();
            double P(double p)=>sorted[Math.Clamp((int)Math.Ceiling(p*sorted.Length)-1,0,sorted.Length-1)];
            Console.WriteLine($"[metadata-831-product] phase={name} n={sorted.Length} p50_ms={P(.5):F3} p95_ms={P(.95):F3} p99_ms={P(.99):F3} max_ms={sorted[^1]:F3}");
        }
        Query Q(params Term[] ts)=>new([ts]);
        Term jp=new(Field.Positive,"日本",Match.Contains), model=new(Field.Model,"test.safetensors");
        var cases=new (string Name,Query Q)[]
        {
            ("dense",Q(jp)),("unique_seed",Q(new Term(Field.Seed,"0"))),
            ("rare_text",Q(new Term(Field.Positive,"rare-831",Match.Contains))),
            ("absent_text",Q(new Term(Field.Positive,"absent-831",Match.Contains))),
            ("absent_model",Q(new Term(Field.Model,"absent-831"))),
            ("seed_model",Q(new Term(Field.Seed,"18446744073709551615"),model)),
            ("or",new Query([[model],[jp]])),("not",Q(jp with {Exclude=true})),
            ("role",Q(model with {Role="model"})),("literal",Q(new Term(Field.Positive,"' OR 1=1 --",Match.Contains)))
        };
        GenerationSearchQuery Product(Query q)=>new(q.Alternatives.Select(g=>(IReadOnlyList<GenerationSearchTerm>)
            g.Select(t=>new GenerationSearchTerm((GenerationSearchField)t.Field,t.Value,(GenerationSearchMatch)t.Match,t.Role,t.Exclude)).ToArray()).ToArray(),
            q.SameStage,q.IncludeUnassociated,q.Family,q.Status);
        var expected=cases.Select(_=>new HashSet<long>()).ToArray();
        var missing=new HashSet<long>();var selected=new List<(MetadataDocument Doc,string Path)>(128);
        var coordinator=new GenerationMetadataCoordinator(repo);
        var watch=Stopwatch.StartNew();
        var resources=new Resources(process,dbPath);
        for(int i=0;i<count;i++)
        {
            token.ThrowIfCancellationRequested();
            var result=await coordinator.LoadAsync(libraryId,relative(i),token);
            var d=result.Document;
            Require(result.Status==GenerationMetadataLoadStatus.Cached&&result.MetadataBytesRead==0&&d is not null,"actual cached document");
            for(int q=0;q<cases.Length;q++)if(Evaluate(d!,cases[q].Q)==Truth.True)expected[q].Add(d!.Source.AssetId);
            if(d!.Status==MetadataStatus.Missing)missing.Add(d.Source.AssetId);
            if(d.Status==MetadataStatus.Recognized&&selected.Count<128)selected.Add((d,relative(i)));
            if(i%256==0)resources.Sample();
        }
        resources.Print("831_oracle_decode",watch.Elapsed.TotalMilliseconds);
        Require(expected[1].Count==1&&expected[2].Count>0&&expected[3].Count==0&&selected.Count==128,"fixture selectivity");
        foreach(var item in selected)
            await repo.SetUserMetadataAsync(libraryId,item.Doc.Source.AssetId,new(Rating:4,Favorite:true,Tags:["831-fixture"]),token);
        await db.CheckpointAsync(token);
        long baseline=new FileInfo(dbPath).Length;
        var pump=new GenerationSearchProjectionPump(repo,libraryId);
        var slices=new List<double>();var foreground=new List<double>();var idle=new List<double>();
        int overlapping=0,active=0;
        for(int i=0;i<64;i++)
        {
            long tick=Stopwatch.GetTimestamp();
            Require((await repo.GetAssetPageAsync(libraryId,64,cancellationToken:token)).Items.Count==64,"idle page");
            idle.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
            await Task.Delay(5,token);
        }
        using var stop=new CancellationTokenSource();
        var probe=Task.Run(async ()=>{
            while(!stop.IsCancellationRequested)
            {
                long tick=Stopwatch.GetTimestamp();bool during=Volatile.Read(ref active)!=0;
                Require((await repo.GetAssetPageAsync(libraryId,64,cancellationToken:token)).Items.Count==64,"foreground page");
                if(foreground.Count<100000){foreground.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);if(during)overlapping++;}
                try{await Task.Delay(20,stop.Token);}catch(OperationCanceledException) when(stop.IsCancellationRequested){break;}
            }
        }, CancellationToken.None);
        int published=0,attempted=0;
        resources=new Resources(process,dbPath);watch.Restart();
        try
        {
            while(true)
            {
                long tick=Stopwatch.GetTimestamp();Volatile.Write(ref active,1);
                GenerationSearchSlice slice;
                try{slice=await pump.RunSliceAsync(()=>true,token);}
                finally{Volatile.Write(ref active,0);}
                slices.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                Require(slice.Scanned<=128&&slice.Attempted<=8&&slice.Deferred==0,"bounded product slice");
                published+=slice.Published;attempted+=slice.Attempted;
                if(slices.Count%32==0)resources.Sample();
                if(slice.Status==GenerationSearchSliceStatus.SweepCompleted)break;
                Require(slice.Status==GenerationSearchSliceStatus.Progress,"build progress");
                await Task.Delay(25,token);
            }
        }
        finally{stop.Cancel();await probe;}
        resources.Print("831_product_build_with_delay_and_page_probe",watch.Elapsed.TotalMilliseconds);
        Require(published==count&&attempted==count&&foreground.Count>0,"all actual publications");
        Report("build_slice",slices);Report("idle_page64",idle);Report("build_page64",foreground);
        Console.WriteLine($"[metadata-831-product] published={published} attempted={attempted} slices={slices.Count} overlap_at_start={overlapping} soft_overruns={slices.Count(x=>x>100)}");
        await db.CheckpointAsync(token);
        long built=new FileInfo(dbPath).Length;
        await using(var c=await db.OpenConnectionAsync(token))
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="SELECT (SELECT count(*) FROM generation_search_document),(SELECT count(*) FROM generation_search_term),(SELECT count(*) FROM generation_search_value);";
            using var r=cmd.ExecuteReader();Require(r.Read()&&r.GetInt64(0)==count&&r.GetInt64(1)>=count/2,"actual high-cardinality tables");
            Console.WriteLine($"[metadata-831-product] db_before={baseline} db_after={built} growth={built-baseline} terms={r.GetInt64(1)} observations={r.GetInt64(2)}");
        }
        LibraryDatabase.ClearPools();
        db=new LibraryDatabase(dbPath);await db.InitializeAsync(token);repo=new LibraryRepository(db);
        pump=new GenerationSearchProjectionPump(repo,libraryId);watch.Restart();
        int repeat=0;
        while(true)
        {
            var slice=await pump.RunSliceAsync(()=>true,token);
            Require(slice.Attempted==0&&slice.Published==0&&slice.Deferred==0,"reopen no-op");
            repeat+=slice.Scanned;if(slice.Status==GenerationSearchSliceStatus.SweepCompleted)break;
        }
        Require(repeat==count,"reopen coverage");
        Console.WriteLine($"[metadata-831-product] reopen_scanned={repeat} repeat_attempts=0 active_wall_ms={watch.Elapsed.TotalMilliseconds:F3}");
        foreach(bool selective in new[]{false,true})
        {
            var ordinary=new AssetQuery(RequiredTags:selective?["831-fixture"]:null,MinRating:selective?4:null,
                Favorite:selective?true:null,SortOrder:AssetSortOrder.ModifiedNewest);
            var ordered=await repo.GetOrderedAssetIdsAsync(libraryId,ordinary,token);
            for(int q=0;q<cases.Length;q++)
            {
                var wanted=ordered.Where(expected[q].Contains).ToArray();
                var query=ordinary with {Generation=Product(cases[q].Q)};
                var pages=new List<double>();var counts=new List<double>();
                for(int trial=0;trial<3;trial++)
                {
                    long tick=Stopwatch.GetTimestamp();
                    var page=await repo.GetAssetPageAsync(libraryId,query,64,cancellationToken:token);
                    pages.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                    Require(page.Items.Select(x=>x.Id).SequenceEqual(wanted.Take(64)),"first64 "+cases[q].Name);
                    tick=Stopwatch.GetTimestamp();long total=await repo.CountAssetsAsync(libraryId,query,token);
                    counts.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                    Require(total==wanted.Length,"count "+cases[q].Name);
                }
                Require((await repo.GetOrderedAssetIdsAsync(libraryId,query,token)).SequenceEqual(wanted),"ordered "+cases[q].Name);
                string name=(selective?"selective_":"all_")+cases[q].Name;
                Report(name+"_page",pages);Report(name+"_count",counts);
                Console.WriteLine($"[metadata-831-product] parity={name} matches={wanted.Length}");
            }
        }
        await CompareProductRoutesAsync(db,repo,libraryId,cases.Select(x=>(x.Name,Product(x.Q))).ToArray(),
            expected,token);
        await CompareSavedSearchesAsync(db,repo,process,dbPath,libraryId,count,
            cases.Select(x=>(x.Name,Product(x.Q))).ToArray(),expected,token);
        // A scheduled cancellation may win before SQLite starts or while
        // it is stepping. Record outcomes, not a timing-sensitive pass gate.
        var cancelQuery=new AssetQuery{Generation=Product(cases[3].Q)};
        var cancelledTimes=new List<double>();int finishedBeforeCancel=0;
        for(int i=0;i<8;i++)
        {
            using var request=CancellationTokenSource.CreateLinkedTokenSource(token);
            long tick=Stopwatch.GetTimestamp();
            var pending=repo.CountAssetsAsync(libraryId,cancelQuery,request.Token);
            request.CancelAfter(2);
            try
            {
                Require(await pending==expected[3].Count,"completed cancellation race exact count");
                finishedBeforeCancel++;
            }
            catch(OperationCanceledException) when(request.IsCancellationRequested&&!token.IsCancellationRequested)
            {
                cancelledTimes.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
            }
            token.ThrowIfCancellationRequested();
            Require(await repo.CountAssetsAsync(libraryId,cancelQuery,token)==expected[3].Count,"post-cancel exact count");
        }
        Report("cancelled_count_request_wall",cancelledTimes);
        Console.WriteLine($"[metadata-831-cancel] requested=8 cancelled={cancelledTimes.Count} completed={finishedBeforeCancel} post_cancel_exact=8");
        var status=new AssetQuery{Generation=new GenerationSearchQuery([],Status:MetadataStatus.Missing)};
        Require((await repo.GetOrderedAssetIdsAsync(libraryId,status,token)).ToHashSet().SetEquals(missing),"status only");
        // Exercise actual guarded cache refresh + projection replacement,
        // with ordinary reads overlapping. Synthetic cache edits only.
        const string marker="refresh-marker-831";
        var changed=new AssetQuery{Generation=new GenerationSearchQuery([[new GenerationSearchTerm(
            GenerationSearchField.Positive,marker,GenerationSearchMatch.Contains)]])};
        var replacements=new List<double>();var noops=new List<double>();
        var updatePages=new List<double>();int updateOverlap=0,updating=0;
        using var updateStop=new CancellationTokenSource();
        var updateProbe=Task.Run(async ()=>{
            while(!updateStop.IsCancellationRequested)
            {
                bool during=Volatile.Read(ref updating)!=0;long tick=Stopwatch.GetTimestamp();
                Require((await repo.GetAssetPageAsync(libraryId,64,cancellationToken:token)).Items.Count==64,"update foreground page");
                if(updatePages.Count<100000){updatePages.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);if(during)updateOverlap++;}
                try{await Task.Delay(5,updateStop.Token);}catch(OperationCanceledException) when(updateStop.IsCancellationRequested){break;}
            }
        }, CancellationToken.None);
        resources=new Resources(process,dbPath);watch.Restart();
        try
        {
            foreach(var item in selected)
            {
                var d=item.Doc;
                var entry=await repo.GetDiscoveredGenerationMetadataEntryAsync(d.Source,item.Path,token);
                Require(entry is not null,"refresh current cache");
                var stages=d.Stages.ToArray();
                var stage=stages[0];
                var prompts=stage.Prompts.ToArray();
                int index=Array.FindIndex(prompts,p=>p.Role=="positive"&&p.CharacterIndex is null);
                Require(index>=0,"refresh positive prompt");
                prompts[index]=prompts[index] with {Text=prompts[index].Text+" "+marker};
                stages[0]=stage with {Prompts=prompts};
                var edited=d with {Stages=stages};
                Volatile.Write(ref updating,1);
                try
                {
                    Require(await repo.RefreshDiscoveredGenerationMetadataAsync(edited,item.Path,entry!.CacheRevision,token),"refresh edit");
                    long tick=Stopwatch.GetTimestamp();
                    Require(await repo.PublishGenerationSearchAsync(d.Source,item.Path,cancellationToken: token)==GenerationSearchPublishOutcome.Published,"publish edit");
                    replacements.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                    tick=Stopwatch.GetTimestamp();
                    Require(await repo.PublishGenerationSearchAsync(d.Source,item.Path,cancellationToken: token)==GenerationSearchPublishOutcome.Unchanged,"repeat edit");
                    noops.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                }
                finally{Volatile.Write(ref updating,0);}
                await Task.Delay(5,token);
            }
            Require((await repo.GetOrderedAssetIdsAsync(libraryId,changed,token)).ToHashSet().SetEquals(selected.Select(x=>x.Doc.Source.AssetId)),"changed IDs");
            foreach(var item in selected)
            {
                var d=item.Doc;
                var entry=await repo.GetDiscoveredGenerationMetadataEntryAsync(d.Source,item.Path,token);
                Require(entry is not null,"restore current cache");
                Volatile.Write(ref updating,1);
                try
                {
                    Require(await repo.RefreshDiscoveredGenerationMetadataAsync(d,item.Path,entry!.CacheRevision,token),"refresh restore");
                    long tick=Stopwatch.GetTimestamp();
                    Require(await repo.PublishGenerationSearchAsync(d.Source,item.Path,cancellationToken: token)==GenerationSearchPublishOutcome.Published,"publish restore");
                    replacements.Add(Stopwatch.GetElapsedTime(tick).TotalMilliseconds);
                }
                finally{Volatile.Write(ref updating,0);}
                await Task.Delay(5,token);
            }
        }
        finally{updateStop.Cancel();await updateProbe;}
        resources.Print("831_product_update_with_page_probe",watch.Elapsed.TotalMilliseconds);
        Require(await repo.CountAssetsAsync(libraryId,changed,token)==0,"restored marker absent");
        for(int q=0;q<cases.Length;q++)
        {
            var restored=await repo.GetOrderedAssetIdsAsync(libraryId,new AssetQuery{Generation=Product(cases[q].Q)},token);
            Require(restored.ToHashSet().SetEquals(expected[q]),"restored parity "+cases[q].Name);
        }
        long horizon=await repo.GetGenerationSearchTermHorizonAsync(token),after=0;int collected=0;
        while(after<horizon)
        {
            var page=await repo.CollectGenerationSearchTermsAsync(after,horizon,token:token);
            Require(page.NextAfterId>after&&page.Visited<=128,"bounded GC");
            after=page.NextAfterId;collected+=page.Deleted;
        }
        Require(collected>0,"orphan terms collected");
        Report("update_replace",replacements);Report("update_noop",noops);Report("update_page64",updatePages);
        Console.WriteLine($"[metadata-831-product] updates={replacements.Count} noops={noops.Count} collected={collected} update_overlap_at_start={updateOverlap}");
        Console.WriteLine("[metadata-831-product] PASS actual product build/reopen/page/count/ordered parity/update/GC");
    }
}
