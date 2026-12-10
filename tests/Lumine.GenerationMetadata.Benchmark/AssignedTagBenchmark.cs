using System.Diagnostics;
using Lumine.Library;

internal static class AssignedTagBenchmark
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("Assigned tag benchmark #841: " + detail);
    }

    // Synthetic catalog only: seed membership in one transaction to avoid
    // conflating query costs with 100k individual UI tagging operations.
    // Product tag-write semantics are covered by AssignedTagQuerySmoke.
    internal static async Task RunAsync(string countArg)
    {
        if (!OperatingSystem.IsWindows() || !int.TryParse(countArg, out int count) ||
            count is not (4000 or 10000 or 100000))
            throw new ArgumentException("Expected Windows and 4000, 10000 or 100000 assets.");
        string root = Path.Combine(Path.GetTempPath(), "lumine-assigned-tags-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var token = timeout.Token;
        try
        {
            string images = Path.Combine(root, "images"), foreign = Path.Combine(root, "foreign");
            Directory.CreateDirectory(images);
            Directory.CreateDirectory(foreign);
            string dbPath = Path.Combine(root, "catalog.db");
            var db = new LibraryDatabase(dbPath);
            await db.InitializeAsync(token);
            var repo = new LibraryRepository(db);
            var lib = await repo.RegisterLibraryAsync("Synthetic assigned tags", images, token);
            var other = await repo.RegisterLibraryAsync("Foreign library", foreign, token);
            var stamp = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
            for (int start = 0; start < count; start += 128)
            {
                var batch = Enumerable.Range(start, Math.Min(128, count - start))
                    .Select(i => new AssetUpsert($"{i:D6}-white_shirt.png", 128 + i, stamp.AddSeconds(i))).ToArray();
                await repo.UpsertAssetsAsync(lib.Id, batch, token);
            }
            await repo.UpsertAssetsAsync(other.Id, [new AssetUpsert("foreign.png", 128, stamp)], token);
            long foreignId = (await repo.GetAssetAsync(other.Id, "foreign.png", token))!.Id;
            await repo.SetAssetTagsAsync(other.Id, foreignId, ["white_shirt", "帽子", "100%_\"quoted\""], token);
            var basis = new AssetQuery(SortOrder: AssetSortOrder.ModifiedOldest);
            var ids = (await repo.GetOrderedAssetIdsAsync(lib.Id, basis, token)).ToArray();
            Require(ids.Length == count && ids.Select((id,i) => id == ids[0] + i).All(x => x),
                "contiguous synthetic IDs in independent timestamp order");
            await db.CheckpointAsync(token);
            long baselineBytes = new FileInfo(dbPath).Length;
            int vocabulary = count / 5;
            // Deliberately leave every tenth image untagged; other images have
            // an approximately uniform vocabulary tag and overlapping dense
            // and sparse literal tags. All expected results below use i, not SQL.
            string[] names = ["white_shirt", "white shirt", "black_shirt", "帽子", "白いシャツ", "100%_\"quoted\""];
            long first = ids[0];
            var seed = Stopwatch.StartNew();
            await using (var c = await db.OpenConnectionAsync(token))
            {
                using var tx = c.BeginTransaction();
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO tags(library_id,name,name_key,created_at_utc_ticks)
                    VALUES($lib,$name,$key,$stamp)
                    """;
                cmd.Parameters.AddWithValue("$lib", lib.Id);
                cmd.Parameters.AddWithValue("$name", "");
                cmd.Parameters.AddWithValue("$key", "");
                cmd.Parameters.AddWithValue("$stamp", stamp.UtcDateTime.Ticks);
                cmd.Prepare();
                foreach (string name in names.Concat(Enumerable.Range(0,vocabulary).Select(i=>$"vocab_{i:D5}")))
                {
                    token.ThrowIfCancellationRequested();
                    cmd.Parameters["$name"].Value = name;
                    cmd.Parameters["$key"].Value = name.ToUpperInvariant();
                    cmd.ExecuteNonQuery();
                }
                using var postings = c.CreateCommand();
                postings.Transaction = tx;
                postings.CommandText = """
                    INSERT INTO asset_tags(asset_id,tag_id,created_at_utc_ticks)
                    SELECT a.id,t.id,$stamp FROM assets a JOIN tags t
                    ON t.library_id=$lib AND t.name_key=printf('VOCAB_%05d',(a.id-$first)%$vocab)
                    WHERE a.library_id=$lib AND (a.id-$first)%10<>0;
                    """;
                postings.Parameters.AddWithValue("$stamp",stamp.UtcDateTime.Ticks);
                postings.Parameters.AddWithValue("$lib",lib.Id);
                postings.Parameters.AddWithValue("$first",first);
                postings.Parameters.AddWithValue("$vocab",vocabulary);
                postings.ExecuteNonQuery();
                string[] conditions = ["i%2=0","i%3=0","i%5=0","i%4=0","i%7=0","i%997=1"];
                for (int j=0;j<names.Length;j++)
                {
                    token.ThrowIfCancellationRequested();
                    using var member = c.CreateCommand();
                    member.Transaction = tx;
                    // Only trusted, fixed fixture expressions are interpolated.
                    member.CommandText = """
                        INSERT INTO asset_tags(asset_id,tag_id,created_at_utc_ticks)
                        SELECT a.id,t.id,$stamp FROM
                          (SELECT id,id-$first AS i FROM assets WHERE library_id=$lib) a
                        JOIN tags t ON t.library_id=$lib AND t.name_key=$key
                        WHERE i%10<>0 AND
                        """ + " " + conditions[j];
                    member.Parameters.AddWithValue("$stamp",stamp.UtcDateTime.Ticks);
                    member.Parameters.AddWithValue("$lib",lib.Id);
                    member.Parameters.AddWithValue("$first",first);
                    member.Parameters.AddWithValue("$key",names[j].ToUpperInvariant());
                    member.ExecuteNonQuery();
                }
                tx.Commit();
            }
            await db.CheckpointAsync(token);
            seed.Stop();
            Console.WriteLine($"[tag-841-benchmark-setup] count={count} vocabulary={vocabulary+names.Length} seed_ms={seed.Elapsed.TotalMilliseconds:F3} baseline_db={baselineBytes} tagged_db={new FileInfo(dbPath).Length}");
            bool Tagged(int i) => i%10!=0;
            bool White(int i) => Tagged(i)&&i%2==0;
            bool Space(int i) => Tagged(i)&&i%3==0;
            bool Black(int i) => Tagged(i)&&i%5==0;
            bool Hat(int i) => Tagged(i)&&i%4==0;
            bool Japanese(int i) => Tagged(i)&&i%7==0;
            bool Literal(int i) => Tagged(i)&&i%997==1;
            AssignedTagTerm Exact(string s,bool not=false)=>new(s,Exclude:not);
            AssignedTagTerm Contains(string s,bool not=false)=>new(s,AssignedTagMatch.Contains,not);
            AssetQuery Query(params IReadOnlyList<AssignedTagTerm>[] groups)=>basis with {AssignedTags=new(groups)};
            var compound=Query([Exact("帽子"),Contains("shirt"),Exact("black_shirt",true)],[Exact("白いシャツ")]);
            bool Compound(int i)=>(Hat(i)&&(White(i)||Space(i)||Black(i))&&!Black(i))||Japanese(i);
            long savedId=(await repo.CreateSavedSearchAsync(lib.Id,"benchmark compound",compound,token)).Id!.Value;
            var reopened=new LibraryRepository(new LibraryDatabase(dbPath));
            var scope=(await reopened.OpenSavedSearchScopeAsync(lib.Id,savedId,token))!;
            var saved=basis with {SavedSearch=scope};
            var cases=new (string Name,AssetQuery Query,Func<int,bool> Match)[]
            {
                ("ordinary",basis,_=>true),
                ("exact_dense",Query([Exact("white_shirt")]),White),
                ("exact_space",Query([Exact("white shirt")]),Space),
                ("contains",Query([Contains("shirt")]),i=>White(i)||Space(i)||Black(i)),
                ("short_cjk",Query([Contains("シャツ")]),Japanese),
                ("literal_sparse",Query([Contains("%_\"")]),Literal),
                ("vocab_exact",Query([Exact("vocab_00001")]),i=>Tagged(i)&&i%vocabulary==1),
                ("vocab_contains",Query([Contains("vocab_000")]),i=>Tagged(i)&&i%vocabulary<100),
                ("not_only",Query([Exact("帽子",true)]),i=>!Hat(i)),
                ("compound",compound,Compound),
                ("saved",saved,Compound),
                ("saved_refined",saved with {AssignedTags=new([[Exact("帽子")]])},i=>Compound(i)&&Hat(i)),
                ("required_intersection",Query([Contains("shirt")]) with {RequiredTags=["帽子"]},i=>(White(i)||Space(i)||Black(i))&&Hat(i)),
                ("no_match",Query([Exact("no_such_tag")]),_=>false)
            };
            using var process=Process.GetCurrentProcess();
            process.Refresh();
            long before=process.WorkingSet64;
            foreach(var item in cases)
            {
                token.ThrowIfCancellationRequested();
                long[] expected=Enumerable.Range(0,count).Where(item.Match).Select(i=>ids[i]).ToArray();
                long t=Stopwatch.GetTimestamp();
                var firstPage=await reopened.GetAssetPageAsync(lib.Id,item.Query,64,cancellationToken:token);
                double firstMs=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                Require(firstPage.Items.Select(x=>x.Id).SequenceEqual(expected.Take(64)),item.Name+" first page");
                t=Stopwatch.GetTimestamp();
                var ordered=await reopened.GetOrderedAssetIdsAsync(lib.Id,item.Query,token);
                double orderMs=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                Require(ordered.SequenceEqual(expected),item.Name+" full order");
                // Validate full keyset traversal with a bounded page size.
                t=Stopwatch.GetTimestamp();
                int offset=0;
                AssetQueryCursor? cursor=null;
                do
                {
                    var page=await reopened.GetAssetPageAsync(lib.Id,item.Query,1000,cursor,token);
                    Require(page.Items.Select(x=>x.Id).SequenceEqual(expected.Skip(offset).Take(1000)),item.Name+" keyset");
                    offset+=page.Items.Count;
                    cursor=page.NextCursor;
                    Require(offset<=expected.Length&&(cursor is null||page.Items.Count>0),item.Name+" keyset progress");
                }while(cursor is not null);
                Require(offset==expected.Length,item.Name+" traversal count");
                double traversalMs=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                // Rank API intentionally caps requests at 512; sample across
                // the entire ordered result and include nonmatches/foreign.
                var probes=ids.Where((_,i)=>i%Math.Max(1,count/48)==0)
                    .Concat(expected.Where((_,i)=>i%Math.Max(1,expected.Length/48)==0))
                    .Append(foreignId).Distinct().ToArray();
                var positions=expected.Select((id,i)=>(id,i)).ToDictionary(x=>x.id,x=>(long)x.i);
                t=Stopwatch.GetTimestamp();
                var ranks=await reopened.GetAssetIndicesAsync(lib.Id,item.Query,probes,token);
                double rankMs=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                Require(ranks.Count==probes.Count(positions.ContainsKey)&&probes.All(id=>
                    positions.TryGetValue(id,out long rank)?ranks.TryGetValue(id,out long actual)&&actual==rank:!ranks.ContainsKey(id)),
                    item.Name+" rank");
                var pages=new double[7];var counts=new double[7];
                for(int trial=0;trial<pages.Length;trial++)
                {
                    t=Stopwatch.GetTimestamp();
                    var page=await reopened.GetAssetPageAsync(lib.Id,item.Query,64,cancellationToken:token);
                    pages[trial]=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                    Require(page.Items.Select(x=>x.Id).SequenceEqual(expected.Take(64)),item.Name+" warm page");
                    t=Stopwatch.GetTimestamp();
                    long actual=await reopened.CountAssetsAsync(lib.Id,item.Query,token);
                    counts[trial]=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                    Require(actual==expected.Length,item.Name+" count");
                }
                Array.Sort(pages);Array.Sort(counts);
                Console.WriteLine($"[tag-841-benchmark-case] count={count} case={item.Name} matches={expected.Length} first_measured_page64_ms={firstMs:F3} warm_page64_median_ms={pages[3]:F3} warm_page64_max_ms={pages[^1]:F3} count_median_ms={counts[3]:F3} count_max_ms={counts[^1]:F3} ordered_ms={orderMs:F3} full_keyset_ms={traversalMs:F3} rank_ms={rankMs:F3} rank_probes={probes.Length}");
            }
            Require(await reopened.CountAssetsAsync(other.Id,saved,token)==0,"saved scope cannot cross library");
            int canceled=0,completedBeforeCancel=0;
            for(int i=0;i<8;i++)
            {
                using var cancel=CancellationTokenSource.CreateLinkedTokenSource(token);
                if(i==0)cancel.Cancel();else cancel.CancelAfter(1);
                var sw=Stopwatch.StartNew();
                try
                {
                    long actual=await reopened.CountAssetsAsync(lib.Id,compound,cancel.Token);
                    Require(actual==Enumerable.Range(0,count).Count(Compound),"racing completed count");
                    completedBeforeCancel++;
                }
                catch(OperationCanceledException) when(cancel.IsCancellationRequested&&!token.IsCancellationRequested){canceled++;}
                Console.WriteLine($"[tag-841-benchmark-cancel] trial={i} elapsed_ms={sw.Elapsed.TotalMilliseconds:F3}");
                Require(await reopened.CountAssetsAsync(lib.Id,compound,token)==Enumerable.Range(0,count).Count(Compound),"retry count");
            }
            Require(canceled>=1&&canceled+completedBeforeCancel==8,"pre-cancel and eight accounted attempts");
            process.Refresh();
            Console.WriteLine($"[tag-841-benchmark-resource] working_set_before={before} after={process.WorkingSet64} lifetime_peak={process.PeakWorkingSet64} canceled={canceled} completed_before_cancel={completedBeforeCancel}");
            Console.WriteLine($"[tag-841-benchmark-suite] PASS count={count} cases={cases.Length}");
        }
        finally
        {
            // Existing test connections may be pooled; release before cleanup.
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(root,recursive:true);
        }
    }
}
