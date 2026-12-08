using System.Diagnostics;
using System.Globalization;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Diagnostic only. Force either complete candidate enumeration or catalog
    // correlation through the actual shared product predicate. This is ID-only
    // first64 (not full AssetInfo materialization), plus exact count, in the
    // same populated catalog. No change to production planner or its budget.
    private static async Task CompareProductRoutesAsync(LibraryDatabase db,LibraryRepository repo,long libraryId,
        (string Name,GenerationSearchQuery Q)[] cases,HashSet<long>[] expected,CancellationToken token)
    {
        foreach(bool selective in new[]{false,true})
        {
            var ordinary=new AssetQuery(RequiredTags:selective?["831-fixture"]:null,MinRating:selective?4:null,
                Favorite:selective?true:null,SortOrder:AssetSortOrder.ModifiedNewest);
            var ordered=await repo.GetOrderedAssetIdsAsync(libraryId,ordinary,token);
            foreach(var name in new[]{"dense","rare_text","absent_text","unique_seed","seed_model","or"})
            {
                int i=Array.FindIndex(cases,x=>x.Name==name);
                var query=ordinary with {Generation=cases[i].Q};
                var wanted=ordered.Where(expected[i].Contains).ToArray();
                // For compound predicates, choose exact before substring;
                // every OR arm remains covered. Not an estimated optimum.
                var anchors=cases[i].Q.Alternatives.Select(g=>g.Where(t=>!t.Exclude).OrderBy(t=>t.Match).First()).ToArray();
                var pageMs=new double[2,3];var countMs=new double[2,3];
                for(int trial=0;trial<3;trial++)
                for(int arm=0;arm<2;arm++)
                {
                    token.ThrowIfCancellationRequested();
                    int route=(arm+trial)%2;
                    await using var c=await db.OpenConnectionAsync(token);
                    using var cmd=c.CreateCommand();
                    string where=LibraryRepository.BuildQueryPredicate(cmd,libraryId,query,null,route==0?null:anchors);
                    const string joins=" FROM assets a LEFT JOIN asset_user_metadata um ON um.asset_id=a.id WHERE ";
                    string pageSql="SELECT a.id"+joins+where+" ORDER BY "+LibraryRepository.GetOrderBy(query.SortOrder)+" LIMIT 64;";
                    string countSql="SELECT count(*)"+joins+where+";";
                    if(trial==0)
                    {
                        cmd.CommandText="EXPLAIN QUERY PLAN "+pageSql;
                        using var plan=cmd.ExecuteReader();
                        var details=new List<string>();
                        while(plan.Read())details.Add(plan.GetString(3));
                        Console.WriteLine("[metadata-831-route-plan] "+name+" selective="+selective+" route="+route+" "+string.Join(" | ",details));
                    }
                    cmd.CommandText=pageSql;
                    long tick=Stopwatch.GetTimestamp();
                    var ids=new List<long>(64);
                    await using(var reader=await cmd.ExecuteReaderAsync(token))
                        while(await reader.ReadAsync(token)){token.ThrowIfCancellationRequested();ids.Add(reader.GetInt64(0));}
                    pageMs[route,trial]=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                    if(!ids.SequenceEqual(wanted.Take(64)))throw new InvalidOperationException("831 route page parity "+name);
                    cmd.CommandText=countSql;tick=Stopwatch.GetTimestamp();
                    long count=Convert.ToInt64(await cmd.ExecuteScalarAsync(token),CultureInfo.InvariantCulture);
                    countMs[route,trial]=Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
                    if(count!=wanted.Length)throw new InvalidOperationException("831 route count parity "+name);
                }
                double Median(double[,] values,int route)=>Enumerable.Range(0,3).Select(t=>values[route,t]).Order().ElementAt(1);
                Console.WriteLine($"[metadata-831-route] query={name} selective={selective} matches={wanted.Length} correlated_page_ms={Median(pageMs,0):F3} candidates_page_ms={Median(pageMs,1):F3} correlated_count_ms={Median(countMs,0):F3} candidates_count_ms={Median(countMs,1):F3}");
            }
        }
        Console.WriteLine("[metadata-831-route] PASS 12 cases x2 exact routes x3 alternating trials");
    }
}
