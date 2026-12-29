using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static class GenerationSearchQuerySmoke
{
    private static void Require(bool ok,string detail)
    {
        if(!ok)throw new InvalidOperationException("Generation search #831 query: "+detail);
    }

    internal static async Task RunAsync(string tempRoot)
    {
        string root=Path.Combine(tempRoot,"generation-query-831");
        string images=Path.Combine(root,"images"),other=Path.Combine(root,"other");
        Directory.CreateDirectory(images);Directory.CreateDirectory(other);
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));
        await db.InitializeAsync();
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("query",images);
        var foreign=await repo.RegisterLibraryAsync("foreign",other);
        var origin=new MetadataProvenance("png","parameters",33);
        const string seed="18446744073709551615";
        const string identity="win-fileid-v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        var modified=new DateTimeOffset(2026,12,1,0,0,0,TimeSpan.Zero);
        GenerationStage Stage(string id,string prompt,string? model=null,ProjectionScope scope=ProjectionScope.DeclaredFlat,
            string? stageSeed=seed)=>new(id,scope,stageSeed,null,null,null,null,null,null,
                [new("positive",prompt,origin),new("negative","blur",origin)],
                model is null?[]:[new(model,"model",null,origin)],[],[]);
        var ids=new long[11];
        var docs=new MetadataDocument?[11];
        var paths=new string[11];
        for(int i=0;i<ids.Length;i++)
        {
            long lib=i==10?foreign.Id:library.Id;
            string relative=(i%2==0?"pick_%/":"other/")+$"fixture-{i}.png";paths[i]=relative;
            await repo.UpsertAssetsAsync(lib,[new AssetUpsert(relative,128+i,modified.AddSeconds(i%3))]);
            var asset=await repo.GetAssetAsync(lib,relative)??throw new InvalidOperationException();
            ids[i]=asset.Id;
            await repo.SetUserMetadataAsync(lib,asset.Id,new(Rating:i%4==0?null:i%5,Favorite:i%2==0,
                Notes:"fixture note",StatusLabel:i%2==0?"Ready":"Review",ColorLabel:"Blue",Tags:["共通"]));
            if(i==8)continue; // No authoritative cache.
            var stamp=new SourceStamp(lib,asset.Id,asset.SourceRevision,asset.FileSize,asset.ModifiedAtUtc.UtcDateTime.Ticks,identity);
            GenerationStage[] stages=i switch
            {
                0=>[Stage("a","日本語 café","m")],
                1=>[Stage("a","日本語 cafe\u0301","m")],
                2=>[Stage("a","日本語","other"),Stage("b","other","m")],
                3=>[Stage("a","other","m")],
                4=>[Stage("a","日本語","m",ProjectionScope.Unassociated)],
                5=>[Stage("a","other",null)],
                6=>[],
                _=>[Stage("a","日本語","m")]
            };
            var status=i==6?MetadataStatus.Missing:i==5?MetadataStatus.Partial:MetadataStatus.Recognized;
            var doc=new MetadataDocument(1,1,stamp,"png",i==6?MetadataFamily.Unknown:MetadataFamily.A1111Compatible,status,
                [],[],stages,[],[],null,null);
            docs[i]=doc;
            Require(await repo.StoreDiscoveredGenerationMetadataAsync(doc,relative),"store "+i);
            if(i!=9)Require(await repo.PublishGenerationSearchAsync(stamp,relative)==GenerationSearchPublishOutcome.Published,"publish "+i);
        }
        // Cache refresh invalidates prior projection without requiring synchronous deletion.
        Require(await repo.RefreshDiscoveredGenerationMetadataAsync(docs[7]! with {Stages=[Stage("a","changed","m")]},paths[7],1),"refresh stale");
        async Task Coverage(GenerationSearchCoverage coverage,params int[] expected)
        {
            var q=new AssetQuery(RequiredTags:["共通"],SortOrder:AssetSortOrder.ModifiedOldest){GenerationCoverage=coverage};
            var actual=await repo.GetOrderedAssetIdsAsync(library.Id,q);
            Require(actual.Order().SequenceEqual(expected.Select(i=>ids[i]).Order()),"coverage ids "+coverage);
            Require(await repo.CountAssetsAsync(library.Id,q)==expected.Length,"coverage count");
            var read=new List<long>();AssetQueryCursor? cursor=null;
            do
            {
                var page=await repo.GetAssetPageAsync(library.Id,q,1,cursor);
                read.AddRange(page.Items.Select(x=>x.Id));cursor=page.NextCursor;
                Require(read.Count<=expected.Length,"coverage page bound");
            }while(cursor is not null);
            Require(read.SequenceEqual(actual),"coverage keyset");
        }
        await Coverage(GenerationSearchCoverage.Current,0,1,2,3,4,5,6);
        await Coverage(GenerationSearchCoverage.AwaitingMetadata,8);
        await Coverage(GenerationSearchCoverage.AwaitingProjection,7,9);
        await Coverage(GenerationSearchCoverage.ConflictingVersionOrIdentity);
        var knownMissing=new AssetQuery{GenerationCoverage=GenerationSearchCoverage.Current,
            Generation=new GenerationSearchQuery([],Status:MetadataStatus.Missing)};
        Require((await repo.GetOrderedAssetIdsAsync(library.Id,knownMissing)).SequenceEqual(new[]{ids[6]}),"known missing not pending");
        await using(var c=await db.OpenConnectionAsync(CancellationToken.None))
        {
            using var cmd=c.CreateCommand();
            cmd.CommandText="UPDATE generation_search_document SET projection_version=99 WHERE asset_id=$asset;";
            cmd.Parameters.AddWithValue("$asset",ids[3]);await cmd.ExecuteNonQueryAsync();
            await Coverage(GenerationSearchCoverage.ConflictingVersionOrIdentity,3);
            await Coverage(GenerationSearchCoverage.Current,0,1,2,4,5,6);
            cmd.CommandText="UPDATE generation_search_document SET projection_version=1 WHERE asset_id=$asset;";
            await cmd.ExecuteNonQueryAsync();
        }
        GenerationSearchTerm jp=new(GenerationSearchField.Positive,"日本",GenerationSearchMatch.Contains);
        GenerationSearchTerm model=new(GenerationSearchField.Model,"m",Role:"model");
        GenerationSearchQuery Q(params GenerationSearchTerm[] ts)=>new([ts]);
        async Task Hits(GenerationSearchQuery generation,params int[] expected)
        {
            var q=new AssetQuery(SortOrder:AssetSortOrder.ModifiedOldest){Generation=generation};
            var actual=await repo.GetOrderedAssetIdsAsync(library.Id,q);
            Require(actual.Order().SequenceEqual(expected.Select(i=>ids[i]).Order()),"typed matches");
            Require(await repo.CountAssetsAsync(library.Id,q)==expected.Length,"typed count");
        }
        await using(var c=await db.OpenConnectionAsync(CancellationToken.None))
        {
            var sparse=await LibraryRepository.ChooseGenerationSearchAnchorsAsync(c,Q(jp,model),CancellationToken.None);
            Require(sparse is {Count:1},"bounded candidate route");
            Require(await LibraryRepository.ChooseGenerationSearchAnchorsAsync(c,Q(model with {Exclude=true}),CancellationToken.None) is null,
                "pure exclusion catalog route");
            var absent=new GenerationSearchTerm(GenerationSearchField.Model,"absent");
            var zero=await LibraryRepository.ChooseGenerationSearchAnchorsAsync(c,Q(absent),CancellationToken.None);
            Require(zero is {Count:1},"zero posting candidate route");
            // More dictionary entries than the probe budget: substring
            // must conservatively fall back instead of counting all terms.
            using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="""
                    WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<129)
                    INSERT INTO generation_search_term(value) SELECT 'probe-'||i FROM seq;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            Require(await LibraryRepository.ChooseGenerationSearchAnchorsAsync(c,Q(jp),CancellationToken.None) is null,
                "large dictionary catalog route");
            Require(await LibraryRepository.ChooseGenerationSearchAnchorsAsync(c,Q(jp,model),CancellationToken.None) is {Count:1},
                "exact anchor remains bounded");
            using(var cmd=c.CreateCommand())
            {
                cmd.CommandText="""
                    WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<129)
                    INSERT INTO generation_search_value(asset_id,ordinal,field,role,term_id)
                    SELECT v.asset_id,v.ordinal,v.field,v.role,v.term_id FROM seq CROSS JOIN
                    (SELECT v.* FROM generation_search_value v JOIN generation_search_term t ON t.id=v.term_id
                     WHERE v.field=2 AND t.value='m' LIMIT 1) v;
                    """;
                await cmd.ExecuteNonQueryAsync();
            }
            Require(await LibraryRepository.ChooseGenerationSearchAnchorsAsync(c,Q(model),CancellationToken.None) is null,
                "dense postings catalog route");
            var dense=new AssetQuery{Generation=Q(jp)};
            var absentText=new AssetQuery{Generation=Q(new GenerationSearchTerm(GenerationSearchField.Positive,"absent-text-831",GenerationSearchMatch.Contains))};
            async Task<IReadOnlyList<GenerationSearchTerm>?> Route(AssetQuery q,bool count,bool firstPage)=>
                await LibraryRepository.ChooseGenerationSearchExecutionAnchorsAsync(c,library.Id,q,count,firstPage,CancellationToken.None);
            Require(await Route(dense,true,false) is {Count:1},"unfiltered exact count candidate execution");
            Require(await Route(dense,false,true) is null,"dense first page stays correlated");
            Require(await Route(absentText,false,true) is {Count:1},"zero prefix hits candidate execution");
            Require(await Route(absentText,false,false) is null,"later page keeps bounded planner");
            Require(await Route(absentText with {Favorite=true},true,false) is null,"ordinary filter count conservative");
            Require(await Route(absentText with {Favorite=true},false,true) is null,"ordinary filter page conservative");
            Require(await Route(absentText with {SortOrder=AssetSortOrder.FileNameAscending},false,true) is null,"non-indexed sort conservative");
            Require(await Route(new AssetQuery{Generation=Q(jp with {Exclude=true})},true,false) is null,"exclusion count conservative");
        }
        await Hits(Q(jp,model),0,1);
        await Hits(Q(jp,model) with {SameStage=false},0,1,2);
        await Hits(Q(jp,model) with {IncludeUnassociated=true},0,1,4);
        await Hits(Q(new GenerationSearchTerm(GenerationSearchField.Positive,"日本語 cafe\u0301")),0,1);
        // Missing recorded model and partial nonmatch stay unknown under NOT.
        await Hits(Q(model with {Exclude=true}),2);
        await Hits(Q(model with {Exclude=true}) with {SameStage=false});
        await Hits(Q(new GenerationSearchTerm(GenerationSearchField.Model,"absent")));
        await Hits(new GenerationSearchQuery([[model],[jp with {Exclude=true}]]),0,1,2,3);
        await Hits(Q(new GenerationSearchTerm(GenerationSearchField.Positive,"' OR 1=1 --",GenerationSearchMatch.Contains)));
        await Hits(new GenerationSearchQuery([[jp],[model]]),0,1,2,3);
        await Hits(new GenerationSearchQuery([],Status:MetadataStatus.Missing),6);
        await Hits(new GenerationSearchQuery([],Status:MetadataStatus.Recognized),0,1,2,3,4);
        await Hits(Q(new GenerationSearchTerm(GenerationSearchField.Seed,seed)),0,1,2,3,5);
        // Reuse all ordinary filters/sorts/cursors rather than implementing a
        // parallel catalog API. Compare against independently known membership.
        var matching=new HashSet<long>{ids[0],ids[1],ids[2]};
        var combined=Q(jp);
        int checks=0;
        foreach(var sort in Enum.GetValues<AssetSortOrder>())
        foreach(var filter in new AssetQuery[]{
            new(SortOrder:sort),new(SearchText:"fixture",SortOrder:sort),
            new(SearchText:"共通",RequiredTags:["共通"],SortOrder:sort),
            new(Favorite:true,FolderPathPrefix:"pick_%",SortOrder:sort),
            new(MinRating:1,MaxRating:4,StatusLabel:"Review",ColorLabel:"blue",SortOrder:sort)})
        {
            var expected=(await repo.GetOrderedAssetIdsAsync(library.Id,filter)).Where(matching.Contains).ToArray();
            var q=filter with {Generation=combined};
            Require((await repo.GetOrderedAssetIdsAsync(library.Id,q)).SequenceEqual(expected),"ordered parity");
            Require(await repo.CountAssetsAsync(library.Id,q)==expected.Length,"combined count");
            var read=new List<long>();AssetQueryCursor? cursor=null;
            do
            {
                var page=await repo.GetAssetPageAsync(library.Id,q,1,cursor);
                read.AddRange(page.Items.Select(x=>x.Id));cursor=page.NextCursor;
                Require(read.Count<=expected.Length,"cursor bounded");
            }while(cursor is not null);
            Require(read.SequenceEqual(expected),"keyset parity");
            var indices=await repo.GetAssetIndicesAsync(library.Id,q,ids);
            Require(indices.Count==expected.Length&&expected.Select((id,i)=>indices.TryGetValue(id,out long rank)&&rank==i).All(x=>x),"tracked rank parity");
            checks++;
        }
        foreach(var invalid in new[]{Q(new GenerationSearchTerm(GenerationSearchField.Seed,"018")),Q(new GenerationSearchTerm(GenerationSearchField.Positive,"x",Role:"model")),new GenerationSearchQuery([])})
        {
            try{await repo.CountAssetsAsync(library.Id,new AssetQuery{Generation=invalid});throw new InvalidOperationException("invalid query accepted");}
            catch(ArgumentException){}
        }
        // Leave a SELECT active at its first row. Cancellation from another
        // thread must interrupt the next sqlite3_step on that same lease.
        // No sleep-dependent assumption about when SQLite starts the VM.
        using(var cancel=new CancellationTokenSource())
        {
            await using var c=await db.OpenConnectionAsync(CancellationToken.None);
            using(var interrupt=GenerationSearchReadInterrupt.Register(c,new AssetQuery{Generation=Q(jp)},cancel.Token))
            {
                using var cmd=c.CreateCommand();
                cmd.CommandText="SELECT 0 UNION ALL SELECT id FROM assets;";
                using var reader=cmd.ExecuteReader();
                Require(reader.Read()&&reader.GetInt64(0)==0,"active native read");
                await Task.Run(()=>cancel.Cancel());
                bool interrupted=false;
                try{_ = reader.Read();}
                catch(Microsoft.Data.Sqlite.SqliteException ex) when(ex.SqliteErrorCode==9){interrupted=true;}
                Require(interrupted,"active SQLite read interrupted");
            }
            // Registration is removed before reusing or returning the handle.
            using var check=c.CreateCommand();check.CommandText="SELECT 1;";
            Require(Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)==1,"same connection usable after interrupt");
        }
        // Separate native leases in the same WAL catalog: cancelling a
        // search must not interrupt another reader or roll back a writer.
        // Keep both readers stepped and the writer transaction active
        // before cancellation; no assumption about timer scheduling.
        using(var cancel=new CancellationTokenSource())
        {
            await using var target=await db.OpenConnectionAsync(CancellationToken.None);
            await using var survivor=await db.OpenConnectionAsync(CancellationToken.None);
            await using var writer=await db.OpenConnectionAsync(CancellationToken.None);
            using(var interrupt=GenerationSearchReadInterrupt.Register(target,new AssetQuery{Generation=Q(jp)},cancel.Token))
            {
                using var targetCmd=target.CreateCommand();
                targetCmd.CommandText="SELECT 0 UNION ALL SELECT id FROM assets;";
                using var targetReader=targetCmd.ExecuteReader();
                Require(targetReader.Read()&&targetReader.GetInt64(0)==0,"target active");
                using var survivorCmd=survivor.CreateCommand();
                survivorCmd.CommandText="SELECT 0 UNION ALL SELECT id FROM assets;";
                using var survivorReader=survivorCmd.ExecuteReader();
                Require(survivorReader.Read()&&survivorReader.GetInt64(0)==0,"other reader active");
                using var tx=writer.BeginTransaction();
                using var write=writer.CreateCommand();
                write.Transaction=tx;
                write.CommandText="INSERT INTO generation_search_term(value) VALUES('cancel-isolation-831');";
                Require(write.ExecuteNonQuery()==1,"other writer active");
                await Task.Run(()=>cancel.Cancel());
                bool interrupted=false;
                try{_ = targetReader.Read();}
                catch(Microsoft.Data.Sqlite.SqliteException ex) when(ex.SqliteErrorCode==9){interrupted=true;}
                Require(interrupted,"target interrupted in shared WAL catalog");
                int survivorRows=0;
                while(survivorReader.Read())survivorRows++;
                Require(survivorRows==ids.Length,"unrelated reader completes exactly");
                tx.Commit();
            }
            using var check=writer.CreateCommand();
            check.CommandText="SELECT count(*) FROM generation_search_term WHERE value='cancel-isolation-831';";
            Require(Convert.ToInt64(check.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)==1,"unrelated write committed");
            check.CommandText="DELETE FROM generation_search_term WHERE value='cancel-isolation-831';";
            Require(check.ExecuteNonQuery()==1,"fixture cleanup");
        }
        // A late cancellation of an earlier request cannot interrupt the
        // next operation on the same connection after scope disposal.
        using(var cancel=new CancellationTokenSource())
        {
            await using var c=await db.OpenConnectionAsync(CancellationToken.None);
            using(GenerationSearchReadInterrupt.Register(c,new AssetQuery{Generation=Q(jp)},cancel.Token))
            {
                using var first=c.CreateCommand();first.CommandText="SELECT 1;";
                Require(Convert.ToInt64(first.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture)==1,"first request complete");
            }
            using var next=c.CreateCommand();
            next.CommandText="SELECT 0 UNION ALL SELECT id FROM assets;";
            using var reader=next.ExecuteReader();
            Require(reader.Read()&&reader.GetInt64(0)==0,"next request active");
            await Task.Run(()=>cancel.Cancel());
            int rows=0;while(reader.Read())rows++;
            Require(rows==ids.Length,"late cancellation cannot reach next request");
        }
        Console.WriteLine("[metadata-831-cancel-isolation] PASS unrelated WAL reader/writer, committed write, disposed registration and late cancellation");
        var cancelQuery=new AssetQuery{Generation=Q(jp)};
        using(var cancel=new CancellationTokenSource())
        {
            cancel.Cancel();
            Func<Task>[] calls=[
                ()=>repo.CountAssetsAsync(library.Id,cancelQuery,cancel.Token),
                ()=>repo.GetOrderedAssetIdsAsync(library.Id,cancelQuery,cancel.Token),
                ()=>repo.GetAssetPageAsync(library.Id,cancelQuery,1,cancellationToken:cancel.Token),
                ()=>repo.GetAssetIndicesAsync(library.Id,cancelQuery,ids,cancel.Token)];
            foreach(var call in calls)
            {
                try{await call();throw new InvalidOperationException("cancelled query returned");}
                catch(OperationCanceledException ex){Require(ex.CancellationToken==cancel.Token,"original cancellation token");}
            }
        }
        Require(await repo.CountAssetsAsync(library.Id,cancelQuery)==3,"catalog usable after cancellation");
        Console.WriteLine("[metadata-831-cancel] PASS active native reader interrupt, same lease recovery, four pre-cancelled product APIs");
        // A no-hit prefix is only a cost hint, never a result boundary.
        // Add 129 newer catalog assets without cached metadata so the
        // first 128 definitely have no hit; all known matches are later.
        var newest=Enumerable.Range(0,129).Select(i=>new AssetUpsert(
            $"prefix-pending-{i:D3}.png",128,modified.AddDays(1))).ToArray();
        await repo.UpsertAssetsAsync(library.Id,newest);
        var lateQuery=new AssetQuery(SortOrder:AssetSortOrder.ModifiedNewest){Generation=Q(jp)};
        await using(var c=await db.OpenConnectionAsync(CancellationToken.None))
        {
            Require(await LibraryRepository.ChooseGenerationSearchExecutionAnchorsAsync(c,library.Id,lateQuery,
                count:false,firstPage:true,CancellationToken.None) is {Count:1},"late match uses complete candidate execution");
        }
        var lateExpected=(await repo.GetOrderedAssetIdsAsync(library.Id,new AssetQuery(SortOrder:AssetSortOrder.ModifiedNewest)))
            .Where(matching.Contains).ToArray();
        Require(lateExpected.Length==3,"late fixture has all original matches");
        var latePage=await repo.GetAssetPageAsync(library.Id,lateQuery,2);
        Require(latePage.Items.Select(x=>x.Id).SequenceEqual(lateExpected.Take(2))&&latePage.NextCursor is not null,
            "matches beyond prefix returned");
        var tailPage=await repo.GetAssetPageAsync(library.Id,lateQuery,2,latePage.NextCursor);
        Require(tailPage.Items.Select(x=>x.Id).SequenceEqual(lateExpected.Skip(2))&&tailPage.NextCursor is null,
            "later page parity after route switch");
        Require(await repo.CountAssetsAsync(library.Id,lateQuery)==lateExpected.Length,"late full count");
        Console.WriteLine("[metadata-831-prefix] PASS 129 pending newer assets, all late matches retained across page route switch");
        Console.WriteLine($"[metadata-831-query] PASS typed membership/status/unknown/refresh, {checks} combined order/count/keyset/rank cases");
    }
}
