using System.Diagnostics;
using System.Numerics;
using Lumine.Core.Similarity;

namespace Lumine.Image.SimilarityExperiment;

internal static class SimilarityCandidateContractSmoke
{
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException("#843 candidate contract: " + detail);
    }
    private static void Reject(Action action)
    {
        try { action(); throw new InvalidOperationException("invalid input accepted"); }
        catch (ArgumentException) { }
    }
    internal static void Run()
    {
        var zero = new SimilarityFingerprint(0,0,0,0,0,0);
        SimilarityCandidateRow Row(long id, ulong d, ulong p, ulong a, ulong b=0, ulong c=0, ulong e=0)
            => new(id, id+10, new(d,p,a,b,c,e));
        SimilarityCandidateRow[] rows =
        [
            Row(1,0,0,0), // self excluded
            Row(2,0,0,0), // candidate, not identical claim
            Row(3,3,ulong.MaxValue>>1,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue>>1),
            Row(4,ulong.MaxValue,1,1),
            Row(5,ulong.MaxValue,ulong.MaxValue>>1,1),
            Row(6,7,3,3),
            Row(7,ulong.MaxValue,ulong.MaxValue>>1,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue,ulong.MaxValue>>1),
            Row(8,0,0,0)
        ];
        Require(SimilarityCandidateSearch.Distances(zero,rows[6].Fingerprint)==new SimilarityDistances(64,63,255),"canonical maximum distances");
        var result=SimilarityCandidateSearch.Search(rows,1,zero,new(2,2,2,3));
        Require(result.MatchCount==6&&result.HasMore&&result.Candidates.Select(x=>x.AssetId).SequenceEqual(new long[]{2,8,4}),"OR, rank, cap, self exclusion and stable ties");
        Require(result.Candidates[0].MatchedMetrics==7&&result.Candidates[0].SourceRevision==12,"evidence and revision");
        var pOnly=SimilarityCandidateSearch.Search(rows,1,zero,new(null,null,1,256));
        Require(pOnly.Candidates.Select(x=>x.AssetId).SequenceEqual(new long[]{2,8,4,5})&&pOnly.MatchCount==4&&pOnly.Candidates.All(x=>x.MatchedMetrics==4),"disabled metrics and exact count");
        Require(SimilarityCandidateSearch.Search([],1,zero,new(0,null,null,1)).MatchCount==0,"empty scope");
        Reject(()=>SimilarityCandidateSearch.Search(rows,1,zero,new(null,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search(rows,1,zero,new(65,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search(rows,1,zero,new(0,null,null,257)));
        Reject(()=>SimilarityCandidateSearch.Search([rows[1],rows[1]],1,zero,new(0,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search([rows[2],rows[1]],1,zero,new(0,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search([new(2,0,zero)],1,zero,new(0,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search(rows,1,zero with { P63=1UL<<63 },new(0,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search([new(2,1,zero with { P255D=1UL<<63 })],1,zero,new(0,null,null,1)));
        Reject(()=>SimilarityCandidateSearch.Search(new SimilarityCandidateRow[SimilarityCandidateSearch.MaxRows+1],1,zero,new(0,null,null,1)));
        using(var stop=new CancellationTokenSource())
        {
            stop.Cancel();
            try
            {
                _=SimilarityCandidateSearch.Search(rows,1,zero,new(0,0,0,1),stop.Token);
                throw new InvalidOperationException("pre-cancel ignored");
            }
            catch(OperationCanceledException) when(stop.IsCancellationRequested){}
        }

        // Synthetic dense/uniform mixed descriptor rows. Independent full
        // sorting oracle; no product catalog, extraction, or cache claim.
        const int n=400_000;
        var random=new Random(843);
        var data=new SimilarityCandidateRow[n];
        byte[] buffer=new byte[8];
        ulong Next()
        {
            random.NextBytes(buffer);
            return System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(buffer);
        }
        for(int i=0;i<n;i++)
        {
            bool dense=i%4==0;
            ulong Mask(ulong x)=>dense?x&0xffUL:x;
            data[i]=Row(i+1,Mask(Next()),Mask(Next())>>1,Mask(Next()),Mask(Next()),Mask(Next()),Mask(Next())>>1);
        }
        // Separate simple oracle with independently computed fractional rank.
        const int scale=1_028_160;
        var expected=data.Skip(1).Select(x=>
        {
            var h=x.Fingerprint;
            int d=BitOperations.PopCount(h.D64),p=BitOperations.PopCount(h.P63);
            int q=BitOperations.PopCount(h.P255A)+BitOperations.PopCount(h.P255B)+BitOperations.PopCount(h.P255C)+BitOperations.PopCount(h.P255D);
            int mask=(d<=6?1:0)|(p<=6?2:0)|(q<=10?4:0);
            int rank=Math.Min(d<=6?d*(scale/64):int.MaxValue,Math.Min(p<=6?p*(scale/63):int.MaxValue,q<=10?q*(scale/255):int.MaxValue));
            return new SimilarityCandidate(x.AssetId,x.SourceRevision,new(d,p,q),rank,mask);
        }).Where(x=>x.MatchedMetrics!=0).ToArray();
        var top=expected.OrderBy(x=>x.NormalizedRank).ThenBy(x=>x.Distances.P255)
            .ThenBy(x=>x.Distances.P63).ThenBy(x=>x.Distances.D64).ThenBy(x=>x.AssetId)
            .ToArray();
        var watch=Stopwatch.StartNew();
        var large=SimilarityCandidateSearch.Search(data,1,zero,new(6,6,10,64));
        double elapsed=watch.Elapsed.TotalMilliseconds;
        Require(large.MatchCount==expected.LongLength&&large.Candidates.SequenceEqual(top.Take(64)),"400k full-sort oracle");
        Console.WriteLine(FormattableString.Invariant($"[similarity-843-candidate-contract] PASS count={n} matches={large.MatchCount} top={large.Candidates.Count} first_measured_ms={elapsed:F3} includes_validation_and_topK=true"));
        foreach(int limit in new[]{128,SimilarityCandidateSearch.MaxResults})
        {
            watch.Restart();
            var expanded=SimilarityCandidateSearch.Search(data,1,zero,new(6,6,10,limit));
            double expandedMs=watch.Elapsed.TotalMilliseconds;
            Require(expanded.MatchCount==expected.LongLength&&expanded.Candidates.SequenceEqual(top.Take(limit))&&
                expanded.Candidates.Take(64).SequenceEqual(large.Candidates),"400k expanded full-sort oracle and unchanged prefix");
            Console.WriteLine(FormattableString.Invariant($"[similarity-843-candidate-expanded] PASS count={n} matches={expanded.MatchCount} top={expanded.Candidates.Count} scan_ms={expandedMs:F3} includes_validation_and_topK=true"));
        }
        long consumed=0;
        SimilarityCandidate? cursor=null;
        foreach(int limit in new[]{64,128,256,64})
        {
            watch.Restart();
            var page=SimilarityCandidateSearch.Search(data,1,zero,new(6,6,10,limit),after:cursor);
            double pageMs=watch.Elapsed.TotalMilliseconds;
            Require(page.MatchCount==expected.LongLength&&page.SkippedCount==consumed&&
                page.Candidates.SequenceEqual(top.Skip((int)consumed).Take(limit))&&page.HasMore,
                "400k adjacent cursor pages and full evidence");
            consumed+=page.Candidates.Count;cursor=page.NextAfter;
            Console.WriteLine(FormattableString.Invariant($"[similarity-843-candidate-page] PASS rows={n} consumed={consumed} scan_ms={pageMs:F3}"));
        }
        var final=SimilarityCandidateSearch.Search(data,1,zero,new(6,6,10,256),after:top[^4]);
        Require(final.SkippedCount==top.Length-3&&final.Candidates.SequenceEqual(top.TakeLast(3))&&
            !final.HasMore&&final.NextAfter is null,"deep cursor tail count");
        var empty=SimilarityCandidateSearch.Search(data,1,zero,new(6,6,10,64),after:top[^1]);
        Require(empty.SkippedCount==expected.LongLength&&empty.Candidates.Count==0&&!empty.HasMore,"past final cursor");

        var ties=Enumerable.Range(1,260).Select(id=>Row(id,0,0,0)).ToArray();
        var tieFirst=SimilarityCandidateSearch.Search(ties,1,zero,new(0,0,0,256));
        var tieLast=SimilarityCandidateSearch.Search(ties,1,zero,new(0,0,0,256),after:tieFirst.NextAfter);
        Require(tieFirst.SkippedCount==0&&tieLast.SkippedCount==256&&tieLast.MatchCount==259&&
            tieLast.Candidates.Select(c=>c.AssetId).SequenceEqual(new long[]{258,259,260})&&!tieLast.HasMore,
            "dense equal-distance boundary rank 257");
        bool rejected=false;
        try{_=SimilarityCandidateSearch.Search(ties,1,zero,new(0,0,0,256),
            after:tieFirst.NextAfter!.Value with{SourceRevision=999});}
        catch(InvalidOperationException){rejected=true;}
        Require(rejected,"changed cursor revision rejected");
        using var cancelPage=new CancellationTokenSource();cancelPage.Cancel();
        bool cancelled=false;
        try{_=SimilarityCandidateSearch.Search(ties,1,zero,new(0,0,0,256),tieFirst.NextAfter,cancelPage.Token);}
        catch(OperationCanceledException){cancelled=true;}
        Require(cancelled,"cancelled cursor request");
    }
}
