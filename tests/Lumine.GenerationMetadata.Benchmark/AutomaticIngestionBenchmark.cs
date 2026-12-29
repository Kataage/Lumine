using System.Diagnostics;
using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

// Actual production coordinator and pump sources linked into the same NativeAOT
// diagnostic as #823. No Avalonia rendering or fabricated technical stamps.
internal static class AutomaticIngestionBenchmark
{
    internal static async Task RunAsync(string countArg,bool searchOnly=false,bool compactOnly=false,bool productOnly=false)
    {
        if (!OperatingSystem.IsWindows() || !int.TryParse(countArg,out int count) ||
            count is not (4000 or 10000 or 100000))
            throw new ArgumentException("Expected 4000, 10000 or 100000.");
        string root=Path.Combine(Path.GetTempPath(),"lumine-auto-825-"+Guid.NewGuid().ToString("N"));
        string images=Path.Combine(root,"images"), dbPath=Path.Combine(root,"catalog","library.db");
        Directory.CreateDirectory(images);
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var token=timeout.Token;
        try
        {
            // Fail fast on the small correctness suite, before generating
            // and ingesting up to 100k files. Keep the same assertions.
            if(productOnly)await GenerationSearchContractSmoke.CheckProductParserFixturesAsync(root,token);
            var originals=Fixtures.Create();
            var variants=Fixtures.CreateVariants(originals);
            // Product arm mixes the previous repeated multi-format corpus
            // with unique parser-backed PNG prompts and seeds. Generate once
            // per setup item; only the product arm uses the changed corpus.
            byte[] empty=originals.Single(x=>x.Name=="missing.png").Bytes;
            Fixture At(int i)=>productOnly&&i%2==0?Fixtures.CreateUniqueProductFixture(empty,i):
                variants[i%originals.Length][(i/originals.Length)%32];
            string Relative(int i)=>$"set-{i/1000:D3}/{i:D6}-{(productOnly&&i%2==0?"unique.png":originals[i%originals.Length].Name)}";
            var db=new LibraryDatabase(dbPath);
            await db.InitializeAsync(token);
            var repo=new LibraryRepository(db);
            var library=await repo.RegisterLibraryAsync("Automatic benchmark",images,token);
            var setup=Stopwatch.StartNew();
            long sourceBytes=0;
            for(int start=0;start<count;start+=128)
            {
                var batch=new List<AssetUpsert>(128);
                for(int i=start;i<Math.Min(start+128,count);i++)
                {
                    token.ThrowIfCancellationRequested();
                    string relative=Relative(i), path=Path.Combine(images,relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path,At(i).Bytes);
                    var info=new FileInfo(path);
                    sourceBytes+=info.Length;
                    batch.Add(new AssetUpsert(relative,info.Length,new DateTimeOffset(info.LastWriteTimeUtc)));
                }
                await repo.UpsertAssetsAsync(library.Id,batch,token);
            }
            Require(await repo.CountAssetsAsync(library.Id,token)==count,"setup count");
            await db.CheckpointAsync(token);
            long baseline=new FileInfo(dbPath).Length;
            Console.WriteLine($"[metadata-825-bench] count={count} corpus=varied source_bytes={sourceBytes} setup_ms={setup.Elapsed.TotalMilliseconds:F3} baseline_db={baseline}");
            await ExplainAsync(db,token);
            using var process=Process.GetCurrentProcess();
            await DiscoveryAsync(repo,process,dbPath,count,128,false,token);
            await DiscoveryAsync(repo,process,dbPath,count,8,false,token);

            var idle=new double[100];
            for(int i=0;i<idle.Length;i++)
            {
                long t=Stopwatch.GetTimestamp();
                Require((await repo.GetAssetPageAsync(library.Id,64,cancellationToken:token)).Items.Count==64,"idle catalog page");
                idle[i]=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                await Task.Delay(20,token);
            }
            Report("foreground_idle_page64",idle);
            // All successful discovered saves measured through the actual guarded
            // repository path. No PRAGMA probes during a timed transaction.
            var persistenceSamples=new List<GenerationMetadataPersistenceTiming>(count);
            var slowSaves=new List<(long Slice,long Save,GenerationMetadataPersistenceTiming Timing)>(11);
            long currentSlice=0;
            var coordinator=new GenerationMetadataCoordinator(repo, timing=>{
                persistenceSamples.Add(timing);
                if(slowSaves.Count<10||timing.TotalMs>slowSaves[^1].Timing.TotalMs)
                {
                    slowSaves.Add((currentSlice,persistenceSamples.Count,timing));
                    slowSaves.Sort((a,b)=>b.Timing.TotalMs.CompareTo(a.Timing.TotalMs));
                    if(slowSaves.Count>10)slowSaves.RemoveAt(10);
                }
            });
            // Exact diagnostic samples, bounded by the fixed fixture size. Allocated
            // before Resources so memory footprint is explicit; not production telemetry.
            var phaseSamples=Enum.GetValues<GenerationIngestionPhase>().ToDictionary(p=>p,p=>new List<double>(count+1));
            var slicePhases=new double[Enum.GetValues<GenerationIngestionPhase>().Length];
            var longestSlices=new List<(long Sequence,double Elapsed,double[] Phases,int Attempted,int Stored)>(11);
            var pump=new GenerationMetadataIngestionPump(repo,coordinator,library.Id,
                observePhase:(phase,ms)=>{phaseSamples[phase].Add(ms);slicePhases[(int)phase]+=ms;});
            // Real query proxy concurrent with pump, not UI frame timing. Deliberately
            // keep eligibility true here to measure contention instead of hiding it.
            var foreground=new List<double>(4096);
            using var probeStop=new CancellationTokenSource();
            GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();
            var resources=new Resources(process,dbPath);
            var wall=Stopwatch.StartNew();
            var probe=Task.Run(async ()=>{
                while(!probeStop.IsCancellationRequested)
                {
                    long t=Stopwatch.GetTimestamp();
                    Require((await repo.GetAssetPageAsync(library.Id,64,cancellationToken:token)).Items.Count==64,"concurrent catalog page");
                    if(foreground.Count<100000)foreground.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                    try{await Task.Delay(20,probeStop.Token);}
                    catch(OperationCanceledException) when(probeStop.IsCancellationRequested){break;}
                }
            });
            long stored=0,attempted=0,scanned=0,bytes=0,slices=0,softOverruns=0;
            double activeMs=0,maxSlice=0;
            try
            {
                while(true)
                {
                    token.ThrowIfCancellationRequested();
                    Array.Clear(slicePhases);
                    currentSlice=slices+1;
                    var slice=await pump.RunSliceAsync(()=>true,token);
                    if(longestSlices.Count<10||slice.Elapsed.TotalMilliseconds>longestSlices[^1].Elapsed)
                    {
                        longestSlices.Add((slices+1,slice.Elapsed.TotalMilliseconds,(double[])slicePhases.Clone(),
                            slice.Attempted,slice.Stored));
                        longestSlices.Sort((a,b)=>b.Elapsed.CompareTo(a.Elapsed));
                        if(longestSlices.Count>10)longestSlices.RemoveAt(10);
                    }
                    Require(slice.Scanned<=8&&slice.Attempted<=8&&slice.Deferred==0&&
                        slice.Status is GenerationIngestionSliceStatus.Progress or GenerationIngestionSliceStatus.SweepCompleted,
                        "bounded successful automatic slice");
                    stored+=slice.Stored;attempted+=slice.Attempted;scanned+=slice.Scanned;bytes+=slice.MetadataBytesRead;
                    slices++;activeMs+=slice.Elapsed.TotalMilliseconds;maxSlice=Math.Max(maxSlice,slice.Elapsed.TotalMilliseconds);
                    if(slice.Elapsed>GenerationMetadataIngestionPump.SoftSliceBudget)softOverruns++;
                    if(slices%32==0)resources.Sample();
                    if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
                    await Task.Delay(GenerationMetadataIngestionPump.RecommendedDelay(slice.Status),token);
                }
            }
            finally{probeStop.Cancel();await probe;}
            wall.Stop();
            Require(stored==count&&attempted==count&&foreground.Count>0,"all automatic stores");
            resources.Print("825_automatic_ingest_with_delay_and_page_probe",wall.Elapsed.TotalMilliseconds);
            Report("foreground_concurrent_page64",foreground.ToArray());
            foreach(var (phase,samples) in phaseSamples)
                if(samples.Count>0)Report("827_completed_phase_"+phase,samples.ToArray());
            foreach(var slow in longestSlices)
            {
                double measured=slow.Phases.Sum();
                Console.WriteLine($"[metadata-827-long-slice] seq={slow.Sequence} elapsed_ms={slow.Elapsed:F3} attempted={slow.Attempted} stored={slow.Stored} discovery_ms={slow.Phases[(int)GenerationIngestionPhase.Discovery]:F3} catalog_ms={slow.Phases[(int)GenerationIngestionPhase.Catalog]:F3} identity_guard_ms={slow.Phases[(int)GenerationIngestionPhase.IdentityGuard]:F3} parse_ms={slow.Phases[(int)GenerationIngestionPhase.Parse]:F3} persist_ms={slow.Phases[(int)GenerationIngestionPhase.Persist]:F3} unaccounted_ms={slow.Elapsed-measured:F3}");
            }
            Require(persistenceSamples.Count==count,"successful guarded saves have exactly one timing");
            foreach(var (name,select) in new (string Name,Func<GenerationMetadataPersistenceTiming,double> Select)[]
            {
                ("validate",x=>x.ValidateMs),("serialize",x=>x.SerializeMs),
                ("compress",x=>x.CompressMs),("open",x=>x.OpenMs),("begin",x=>x.BeginMs),
                ("prepare",x=>x.PrepareMs),("execute",x=>x.ExecuteMs),("commit",x=>x.CommitMs),
                ("total",x=>x.TotalMs)
            })
                Report("827_persist_"+name,persistenceSamples.Select(select).ToArray());
            foreach(var slow in slowSaves)
            {
                var t=slow.Timing;
                Console.WriteLine($"[metadata-827-slow-save] slice={slow.Slice} save={slow.Save} total_ms={t.TotalMs:F3} validate_ms={t.ValidateMs:F3} serialize_ms={t.SerializeMs:F3} compress_ms={t.CompressMs:F3} open_ms={t.OpenMs:F3} begin_ms={t.BeginMs:F3} prepare_ms={t.PrepareMs:F3} execute_ms={t.ExecuteMs:F3} commit_ms={t.CommitMs:F3}");
            }
            // Outside the timed arm, report the actual explicit checkpoint
            // separately. Do not equate this with automatic checkpoint time.
            phaseSamples.Clear();
            persistenceSamples.Clear();
            Console.WriteLine($"[metadata-825-bench] stored={stored} attempted={attempted} scanned={scanned} slices={slices} active_slice_ms={activeMs:F3} max_slice_ms={maxSlice:F3} soft_overruns={softOverruns} metadata_stream_bytes={bytes}");
            long checkpointStarted=Stopwatch.GetTimestamp();
            await db.CheckpointAsync(token);
            Console.WriteLine($"[metadata-827-explicit-checkpoint] elapsed_ms={Stopwatch.GetElapsedTime(checkpointStarted).TotalMilliseconds:F3} outside_timed_ingestion=true");
            Console.WriteLine($"[metadata-825-bench] checkpointed_db={new FileInfo(dbPath).Length} growth={new FileInfo(dbPath).Length-baseline}");
            LibraryDatabase.ClearPools();
            db=new LibraryDatabase(dbPath);await db.InitializeAsync(token);
            repo=new LibraryRepository(db);
            // Separate diagnostic process/job with its own unchanged 40-minute
            // budget. The existing ingestion invocation still executes every
            // original discovery, readback, no-op and pressure regression.
            if(productOnly)
            {
                await GenerationSearchContractSmoke.CompareProductAsync(repo,db,process,dbPath,library.Id,count,Relative,token);
                Console.WriteLine("[metadata-831-product-suite] PASS count="+count);
                return;
            }
            if(searchOnly)
            {
                await GenerationSearchContractSmoke.CheckProjectionLifecycleAsync(root,token);
                await GenerationSearchContractSmoke.ComparePersistedAsync(repo,db,process,root,library.Id,count,Relative,token,compactOnly);
                if(compactOnly)Console.WriteLine("[metadata-829-compact-suite] PASS count="+count);
                Console.WriteLine("[metadata-829-search-suite] PASS count="+count);
                return;
            }
            await DiscoveryAsync(repo,process,dbPath,count,128,true,token);
            await DiscoveryAsync(repo,process,dbPath,count,8,true,token);
            coordinator=new GenerationMetadataCoordinator(repo);
            resources=new Resources(process,dbPath);wall.Restart();
            for(int i=0;i<count;i++)
            {
                var result=await coordinator.LoadAsync(library.Id,Relative(i),token);
                var doc=result.Document;
                Require(result.Status==GenerationMetadataLoadStatus.Cached&&result.MetadataBytesRead==0&&doc is not null,
                    "guarded independent cached read "+i);
                var fixture=At(i);
                if(fixture.Positive is null)Require(doc!.Status==MetadataStatus.Missing&&doc.RawText.Count==0,"negative "+i);
                else
                {
                    var stage=doc!.Stages.Single();
                    Require(stage.SeedDecimal=="18446744073709551615"&&
                        stage.Prompts.Any(p=>p.Role=="positive"&&p.Text==fixture.Positive)&&
                        stage.Prompts.Any(p=>p.Role=="negative"&&p.Text=="blur")&&doc.RawText.Count>0,"exact values "+i);
                }
                if(i%256==0)resources.Sample();
            }
            wall.Stop();resources.Print("825_independent_cached_readback",wall.Elapsed.TotalMilliseconds);
            // Actual pump no-op sweep, including real inter-slice delays.
            pump=new GenerationMetadataIngestionPump(repo,coordinator,library.Id);
            resources=new Resources(process,dbPath);wall.Restart();
            long currentScanned=0,currentSlices=0;
            while(true)
            {
                var slice=await pump.RunSliceAsync(()=>true,token);
                Require(slice.Attempted==0&&slice.Stored==0&&slice.MetadataBytesRead==0&&slice.Deferred==0,"no-op sweep");
                currentScanned+=slice.Scanned;currentSlices++;
                if(currentSlices%32==0)resources.Sample();
                if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
                Require(slice.Status==GenerationIngestionSliceStatus.Progress,"no-op progress");
                await Task.Delay(GenerationMetadataIngestionPump.RecommendedDelay(slice.Status),token);
            }
            wall.Stop();resources.Print("825_current_pump_with_delay",wall.Elapsed.TotalMilliseconds);
            Require(currentScanned==count,"all current rows visited");
            Console.WriteLine($"[metadata-825-bench] baseline_current_slices={currentSlices} baseline_current_wall_ms={wall.Elapsed.TotalMilliseconds:F3}");
            // Compare against a sparse-discovery candidate on the same populated
            // catalog, with identical delays. Keep original dense-ingest baseline.
            pump=new GenerationMetadataIngestionPump(repo,coordinator,library.Id,adaptiveDiscovery:true);
            resources=new Resources(process,dbPath);wall.Restart();
            long adaptiveScanned=0,adaptiveSlices=0;
            while(true)
            {
                var slice=await pump.RunSliceAsync(()=>true,token);
                Require(slice.Scanned<=LibraryRepository.MaxGenerationMetadataDiscoveryPageSize &&
                    slice.Attempted==0&&slice.Stored==0&&slice.MetadataBytesRead==0&&slice.Deferred==0,"adaptive no-op");
                adaptiveScanned+=slice.Scanned;adaptiveSlices++;
                if(adaptiveSlices%32==0)resources.Sample();
                if(slice.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
                Require(slice.Status==GenerationIngestionSliceStatus.Progress,"adaptive progress");
                await Task.Delay(GenerationMetadataIngestionPump.RecommendedDelay(slice.Status),token);
            }
            wall.Stop();resources.Print("825_adaptive_current_pump_with_delay",wall.Elapsed.TotalMilliseconds);
            Require(adaptiveScanned==count&&adaptiveSlices<currentSlices,"adaptive current rows and fewer slices");
            Console.WriteLine($"[metadata-825-bench] PASS stored={stored} readback={count} current_scanned={currentScanned} current_slices={currentSlices} adaptive_scanned={adaptiveScanned} adaptive_slices={adaptiveSlices} current_attempted=0");
            await ScopedDiscoveryBenchmark.RunAsync(db,repo,process,dbPath,root,library.Id,count,token);
            // Real same-source NativeAOT comparison: trigger a deterministic
            // synthetic foreground event at parse completion, not a physical UI event.
            // Isolated DBs keep original 4k/10k/100k cache untouched.
            foreach(var (mode,candidate) in new[]{("baseline_a",false),("candidate_a",true),("candidate_b",true),("baseline_b",false)})
            {
                string armPath=Path.Combine(root,"phase-"+mode,"library.db");
                var armDb=new LibraryDatabase(armPath);
                await armDb.InitializeAsync(token);
                var armRepo=new LibraryRepository(armDb);
                var armLibrary=await armRepo.RegisterLibraryAsync("Phase comparison",images,token);
                const int sampleCount=32;
                var batch=new List<AssetUpsert>(sampleCount);
                for(int i=0;i<sampleCount;i++)
                {
                    var info=new FileInfo(Path.Combine(images,Relative(i)));
                    batch.Add(new AssetUpsert(Relative(i),info.Length,new DateTimeOffset(info.LastWriteTimeUtc)));
                }
                await armRepo.UpsertAssetsAsync(armLibrary.Id,batch,token);
                var armService=new GenerationMetadataCoordinator(armRepo);
                int committedAfterPressure=0,pausedBeforeCommit=0,parses=0;
                long discardedBytes=0;
                var pressured=new double[sampleCount];var resumed=new double[sampleCount];
                var elapsed=Stopwatch.StartNew();
                for(int i=0;i<sampleCount;i++)
                {
                    var asset=await armRepo.GetAssetAsync(armLibrary.Id,Relative(i),token)??throw new InvalidOperationException();
                    var page=await armRepo.DiscoverGenerationMetadataAsync(asset.Id-1,asset.Id,1,token);
                    var item=page.Items.Single();
                    bool allow=true;
                    long began=Stopwatch.GetTimestamp();
                    var result=await armService.LoadDiscoveredAsync(item,token: token,
                        canContinue: candidate?()=>allow:null,observePhase: (phase,ms)=>{
                            if(phase==GenerationIngestionPhase.Parse){parses++;allow=false;}
                            if(phase==GenerationIngestionPhase.Persist&&!allow)committedAfterPressure++;
                        });
                    pressured[i]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    Require(!allow,"synthetic pressure reached");
                    began=Stopwatch.GetTimestamp();
                    if(candidate)
                    {
                        Require(result.Status==GenerationMetadataLoadStatus.ForegroundPaused&&result.Document is null,
                            "candidate yields before persistence");
                        pausedBeforeCommit++;discardedBytes+=result.MetadataBytesRead;
                        Require((await armRepo.DiscoverGenerationMetadataAsync(asset.Id-1,asset.Id,1,token)).Items.Single()==item,
                            "candidate remains eligible");
                        allow=true;
                        result=await armService.LoadDiscoveredAsync(item,token: token,canContinue: ()=>allow,observePhase: (phase,ms)=>{
                            if(phase==GenerationIngestionPhase.Parse)parses++;
                        });
                    }
                    resumed[i]=Stopwatch.GetElapsedTime(began).TotalMilliseconds;
                    Require(result.Status==GenerationMetadataLoadStatus.Stored&&result.Document is not null,
                        "phase comparison eventual store");
                    Require((await armRepo.GetGenerationMetadataEntryAsync(result.Document!.Source,token))?.CacheRevision==1,
                        "exactly one guarded commit");
                    Require(File.ReadAllBytes(Path.Combine(images,Relative(i))).SequenceEqual(At(i).Bytes),
                        "phase original unchanged");
                }
                elapsed.Stop();
                Require(committedAfterPressure==(candidate?0:sampleCount)&&pausedBeforeCommit==(candidate?sampleCount:0)&&
                    parses==(candidate?sampleCount*2:sampleCount),"phase comparison exact effects");
                Report("827_phase_pressure_"+mode,pressured);
                if(candidate)Report("827_phase_resume_"+mode,resumed);
                Console.WriteLine($"[metadata-827-phase-comparison] mode={mode} count={sampleCount} commits_after_signal={committedAfterPressure} pauses={pausedBeforeCommit} parses={parses} discarded_bytes={discardedBytes} wall_ms={elapsed.Elapsed.TotalMilliseconds:F3} source_integrity=true");
            }
            // Same actual pump and sources, four isolated catalog arms.
            // Unlike the direct coordinator test above, exercise cursor, delay,
            // no-op and foreground catalog queries during scheduled pressure.
            foreach(var (mode,candidate) in new[]{("baseline_a",false),("candidate_a",true),("candidate_b",true),("baseline_b",false)})
                await RunPressureArmAsync(mode,candidate);

            async Task RunPressureArmAsync(string mode,bool candidate)
            {
                const int sampleCount=128,bursts=8,queriesPerBurst=4;
                string armPath=Path.Combine(root,"pump-pressure-"+mode,"library.db");
                var armDb=new LibraryDatabase(armPath);
                await armDb.InitializeAsync(token);
                var armRepo=new LibraryRepository(armDb);
                var armLibrary=await armRepo.RegisterLibraryAsync("Pump pressure comparison",images,token);
                var batch=new List<AssetUpsert>(sampleCount);
                for(int i=0;i<sampleCount;i++)
                {
                    var info=new FileInfo(Path.Combine(images,Relative(i)));
                    batch.Add(new AssetUpsert(Relative(i),info.Length,new DateTimeOffset(info.LastWriteTimeUtc)));
                }
                await armRepo.UpsertAssetsAsync(armLibrary.Id,batch,token);
                await armDb.CheckpointAsync(token);
                var armService=new GenerationMetadataCoordinator(armRepo);
                int active=0,commitsAfterSignal=0,signals=0,finished=0,overlappingStarts=0;
                long signaledAt=0;
                TaskCompletionSource<bool>? pending=null;
                var armPump=new GenerationMetadataIngestionPump(armRepo,armService,armLibrary.Id,
                    adaptiveDiscovery:true,cooperativeCandidate:candidate,adaptiveScopedDiscovery:true,
                    observePhase:(phase,ms)=>{
                        if(phase==GenerationIngestionPhase.Parse&&pending is { } trigger&&
                            Interlocked.CompareExchange(ref active,1,0)==0)
                        {
                            signaledAt=Stopwatch.GetTimestamp();
                            signals++;
                            trigger.TrySetResult(true);
                        }
                        if(phase==GenerationIngestionPhase.Persist&&Volatile.Read(ref active)!=0)
                            commitsAfterSignal++;
                    });
                bool CanRun()=>Volatile.Read(ref active)==0;
                var querySamples=new List<double>(bursts*queriesPerBurst);
                var dispatchSamples=new List<double>(bursts);
                var pressureSlices=new List<double>(bursts);
                var allSlices=new List<double>(sampleCount+bursts*2);
                int stores=0,attempts=0,pauses=0,sliceCount=0;
                long streamBytes=0;
                bool completed=false;
                void Record(GenerationIngestionSlice slice)
                {
                    Require(!completed&&slice.Scanned<=128&&slice.Attempted<=8&&slice.Deferred==0&&
                        slice.Status!=GenerationIngestionSliceStatus.Busy,"pressure pump bounded progress");
                    stores+=slice.Stored;attempts+=slice.Attempted;streamBytes+=slice.MetadataBytesRead;
                    allSlices.Add(slice.Elapsed.TotalMilliseconds);
                    if(slice.Status==GenerationIngestionSliceStatus.Paused)pauses++;
                    completed=slice.Status==GenerationIngestionSliceStatus.SweepCompleted;
                    Require(++sliceCount<=sampleCount+bursts*2,"pressure sweep finite");
                }
                Task DelayAsync(GenerationIngestionSlice slice)=>completed?Task.CompletedTask:
                    Task.Delay(GenerationMetadataIngestionPump.RecommendedDelay(slice.Status),token);
                var armResources=new Resources(process,armPath);
                var armWall=Stopwatch.StartNew();
                for(int burst=0;burst<bursts;burst++)
                {
                    Require(!completed&&CanRun(),"pressure round starts eligible");
                    var trigger=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    pending=trigger;
                    Volatile.Write(ref finished,0);
                    var queryTask=Task.Run(async ()=>{
                        if(!await trigger.Task.WaitAsync(token))return;
                        dispatchSamples.Add(Stopwatch.GetElapsedTime(signaledAt).TotalMilliseconds);
                        for(int j=0;j<queriesPerBurst;j++)
                        {
                            if(Volatile.Read(ref finished)==0)overlappingStarts++;
                            long t=Stopwatch.GetTimestamp();
                            var page=await armRepo.GetAssetPageAsync(armLibrary.Id,64,cancellationToken:token);
                            Require(page.Items.Count==64,"pressure foreground page64");
                            querySamples.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
                            if(j+1<queriesPerBurst)await Task.Delay(10,token);
                        }
                    },token);
                    GenerationIngestionSlice pressured;
                    try{pressured=await armPump.RunSliceAsync(CanRun,token);}
                    finally
                    {
                        Volatile.Write(ref finished,1);
                        trigger.TrySetResult(false);
                        try{await queryTask;}
                        finally{pending=null;Volatile.Write(ref active,0);}
                    }
                    Record(pressured);
                    pressureSlices.Add(pressured.Elapsed.TotalMilliseconds);
                    Require(signals==burst+1&&pressured.Attempted==1&&
                        pressured.Stored==(candidate?0:1)&&!completed,"exact pressure pulse outcome");
                    await DelayAsync(pressured);
                    var quiet=await armPump.RunSliceAsync(CanRun,token);
                    Record(quiet);
                    Require(quiet.Stored>0,"quiet slice guarantees progress");
                    await DelayAsync(quiet);
                    armResources.Sample();
                }
                while(!completed)
                {
                    var quiet=await armPump.RunSliceAsync(CanRun,token);
                    Record(quiet);
                    await DelayAsync(quiet);
                    if(sliceCount%8==0)armResources.Sample();
                }
                armWall.Stop();
                armResources.Print("827_pressure_pump_"+mode,armWall.Elapsed.TotalMilliseconds);
                Require(stores==sampleCount&&attempts==sampleCount+(candidate?bursts:0)&&
                    commitsAfterSignal==(candidate?0:bursts)&&querySamples.Count==bursts*queriesPerBurst,
                    "pressure arm exact stores/attempts/signals/queries");
                Report("827_pressure_foreground_page64_"+mode,querySamples.ToArray());
                Report("827_pressure_query_dispatch_"+mode,dispatchSamples.ToArray());
                Report("827_pressure_triggered_slice_"+mode,pressureSlices.ToArray());
                Report("827_pressure_all_slices_"+mode,allSlices.ToArray());
                // Source integrity, exact values and cache revision independent
                // of pressure scheduling, then a repeat zero-attempt sweep.
                for(int i=0;i<sampleCount;i++)
                {
                    var result=await armService.LoadAsync(armLibrary.Id,Relative(i),token);
                    Require(result.Status==GenerationMetadataLoadStatus.Cached&&result.Document is not null&&
                        result.MetadataBytesRead==0,"pressure readback");
                    var doc=result.Document!;
                    Require((await armRepo.GetGenerationMetadataEntryAsync(doc.Source,token))?.CacheRevision==1,
                        "pressure one cache revision");
                    var fixture=At(i);
                    if(fixture.Positive is null)Require(doc.Status==MetadataStatus.Missing,"pressure negative readback");
                    else Require(doc.Stages.Single().SeedDecimal=="18446744073709551615"&&
                        doc.Stages.Single().Prompts.Any(p=>p.Role=="positive"&&p.Text==fixture.Positive),
                        "pressure exact prompt/seed");
                    Require(File.ReadAllBytes(Path.Combine(images,Relative(i))).SequenceEqual(fixture.Bytes),
                        "pressure original unchanged");
                }
                int repeatPages=0,repeatScanned=0;
                while(true)
                {
                    var repeat=await armPump.RunSliceAsync(CanRun,token);
                    Require(repeat.Attempted==0&&repeat.Stored==0&&repeat.Deferred==0&&repeat.MetadataBytesRead==0&&
                        ++repeatPages<=sampleCount+1,"pressure no-op sweep");
                    repeatScanned+=repeat.Scanned;
                    if(repeat.Status==GenerationIngestionSliceStatus.SweepCompleted)break;
                    Require(repeat.Status==GenerationIngestionSliceStatus.Progress,"pressure no-op progress");
                }
                Require(repeatScanned==sampleCount,"pressure no-op scanned");
                Console.WriteLine($"[metadata-827-pressure-pump] mode={mode} stored={stores} attempted={attempts} signals={signals} commits_after_signal={commitsAfterSignal} pauses={pauses} slices={sliceCount} stream_bytes={streamBytes} queries={querySamples.Count} queries_started_before_slice_return={overlappingStarts} wall_ms={armWall.Elapsed.TotalMilliseconds:F3} repeat_attempted=0 source_integrity=true");
            }
        }
        finally{LibraryDatabase.ClearPools();Directory.Delete(root,true);}
    }

    private static async Task ExplainAsync(LibraryDatabase db,CancellationToken token)
    {
        await using var connection=await db.OpenConnectionAsync(token);
        await using var command=connection.CreateCommand();
        command.CommandText="EXPLAIN QUERY PLAN "+LibraryRepository.GenerationMetadataDiscoverySql;
        command.Parameters.AddWithValue("$after",0L);
        command.Parameters.AddWithValue("$through",long.MaxValue);
        command.Parameters.AddWithValue("$limit",128);
        command.Parameters.AddWithValue("$contract",GenerationMetadataVersions.ContractVersion);
        command.Parameters.AddWithValue("$parser",GenerationMetadataVersions.ParserVersion);
        await using var reader=await command.ExecuteReaderAsync(token);
        while(await reader.ReadAsync(token))
            Console.WriteLine("[metadata-825-plan] "+reader.GetString(3));
    }

    private static async Task DiscoveryAsync(LibraryRepository repo,Process process,string dbPath,int count,
        int limit,bool current,CancellationToken token)
    {
        var resources=new Resources(process,dbPath);
        var wall=Stopwatch.StartNew();
        long horizon=await repo.GetGenerationMetadataDiscoveryHorizonAsync(token),after=0,scanned=0,items=0,cached=0,pages=0;
        while(true)
        {
            var page=await repo.DiscoverGenerationMetadataAsync(after,horizon,limit,token);
            Require(page.Scanned<=limit&&page.Items.Count<=limit&&page.NextAfterId>after,"discovery bounds");
            scanned+=page.Scanned;items+=page.Items.Count;cached+=page.Current;pages++;after=page.NextAfterId;
            if(pages%32==0)resources.Sample();
            if(page.Completed)break;
        }
        wall.Stop();resources.Print($"825_discovery_{(current?"current":"new")}_{limit}",wall.Elapsed.TotalMilliseconds);
        Require(scanned==count&&items==(current?0:count)&&cached==(current?count:0),"discovery classification");
        Console.WriteLine($"[metadata-825-discovery-bench] limit={limit} current={current} pages={pages} scanned={scanned} candidates={items} cached={cached}");
    }

    private static void Report(string mode,double[] values)
    {
        Array.Sort(values);
        double P(double p)=>values[Math.Clamp((int)Math.Ceiling(p*values.Length)-1,0,values.Length-1)];
        Console.WriteLine($"[metadata-825-bench] mode={mode} n={values.Length} p50_ms={P(.5):F5} p95_ms={P(.95):F5} p99_ms={P(.99):F5} max_ms={values[^1]:F5}");
    }

    private static void Require(bool ok,string detail)
    {if(!ok)throw new InvalidOperationException("Automatic ingestion #825: "+detail);}
}
