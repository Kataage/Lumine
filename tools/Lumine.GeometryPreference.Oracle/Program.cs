using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Lumine.Core.Similarity;

if(!OperatingSystem.IsWindows()||System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Windows NativeAOT required");
if(args.Length!=1)throw new ArgumentException("numeric report path");
const int limit=64;
static void Require(bool ok,string reason){if(!ok)throw new InvalidDataException(reason);}
static ulong Next(Random r)=>unchecked((ulong)r.NextInt64())^((ulong)r.Next(2)<<63);
static SimilarityFingerprint RandomFingerprint(Random r)=>new(Next(r),Next(r)&long.MaxValue,Next(r),Next(r),Next(r),Next(r)&long.MaxValue);
static SimilarityFingerprint Perturb(SimilarityFingerprint f,int one,int two)
    =>f with{P63=f.P63^(1UL<<(one%63)),P255A=f.P255A^(1UL<<(two%64))};
static SimilarityGeometryCandidate[] Reference(SimilarityCandidateRow[] rows,long source,SimilarityFingerprint[] variants,
    SimilarityGeometryQueryPolicy policy)
{
    var all=new List<SimilarityGeometryCandidate>(rows.Length);
    foreach(var row in rows)
    {
        if(row.AssetId==source)continue;
        var hypotheses=new List<SimilarityGeometryCandidate>(variants.Length);
        for(int j=0;j<variants.Length;j++)
        {
            var v=variants[j];var f=row.Fingerprint;
            int p=BitOperations.PopCount(f.P63^v.P63);
            int q=BitOperations.PopCount(f.P255A^v.P255A)+BitOperations.PopCount(f.P255B^v.P255B)+
                BitOperations.PopCount(f.P255C^v.P255C)+BitOperations.PopCount(f.P255D^v.P255D);
            bool a=policy.P63Radius is int rp&&p<=rp,b=policy.P255Radius is int rq&&q<=rq;
            if(!a&&!b)continue;
            int rank=Math.Min(a?p*255:int.MaxValue,b?q*63:int.MaxValue);
            hypotheses.Add(new(row.AssetId,row.SourceRevision,j,p,q,rank,(a?1:0)+(b?2:0)));
        }
        if(hypotheses.Count>0)all.Add(hypotheses.OrderBy(x=>x.NormalizedRank).ThenBy(x=>x.P255Distance)
            .ThenBy(x=>x.P63Distance).ThenBy(x=>x.HypothesisId).First());
    }
    return all.OrderBy(x=>policy.PreferTransformedHypotheses&&x.HypothesisId==0?1:0).ThenBy(x=>x.NormalizedRank)
        .ThenBy(x=>x.P255Distance).ThenBy(x=>x.P63Distance).ThenBy(x=>x.HypothesisId).ThenBy(x=>x.AssetId).ToArray();
}
static void Check(SimilarityGeometrySearchResult actual,SimilarityGeometryCandidate[] oracle,int cap,string tag)
{
    Require(actual.MatchCount==oracle.Length&&actual.Candidates.SequenceEqual(oracle.Take(cap))
        &&actual.HasMore==(oracle.Length>cap),tag);
}
static (SimilarityGeometrySearchResult result,double ms,long bytes) Timed(Func<SimilarityGeometrySearchResult> op)
{
    long before=GC.GetAllocatedBytesForCurrentThread();var clock=Stopwatch.StartNew();var result=op();clock.Stop();
    return(result,clock.Elapsed.TotalMilliseconds,GC.GetAllocatedBytesForCurrentThread()-before);
}
using var writer=new Utf8JsonWriter(File.Create(args[0]),new JsonWriterOptions{Indented=true});
writer.WriteStartObject();writer.WriteStartArray("cases");
int cells=0;
foreach(int n in new[]{4000,10000,100000,400000})
foreach(string distribution in new[]{"uniform","dense"})
{
    var random=new Random(843+n+(distribution=="dense"?1:0));
    SimilarityFingerprint[] variants=Enumerable.Range(0,17).Select(_=>RandomFingerprint(random)).ToArray();
    // Two equal hypotheses test tie priority, while injected identity and
    // transformed rows outrun each other when the list is truncated.
    variants[16]=variants[1];
    var rows=new SimilarityCandidateRow[n];
    for(int i=0;i<n;i++)
    {
        var f=distribution=="dense"&&i%3!=0
            ?Perturb(variants[i%17],i,i/17):RandomFingerprint(random);
        if(i%257==0)f=variants[0];if(i%263==1)f=variants[1];
        rows[i]=new(i+1,1+i%13,f);
    }
    const long source=1;
    SimilarityGeometryQueryPolicy policy=new(8,24,limit);
    var original=Reference(rows,source,variants,policy);
    var transformed=Reference(rows,source,variants,policy with{PreferTransformedHypotheses=true});
    Require(original.Length==transformed.Length&&original.OrderBy(c=>c.AssetId).SequenceEqual(transformed.OrderBy(c=>c.AssetId)),"candidate evidence roster");
    Require(transformed.TakeWhile(c=>c.HypothesisId!=0).Count()>0&&original.Any(c=>c.HypothesisId==0),"test must contain both groups");
    foreach(int cap in new[]{1,64,256})
    {
        var p=policy with{Limit=cap};
        Check(LegacyGeometrySearch.Search(rows,source,variants,p),original,cap,"legacy oracle");
        Check(SimilarityGeometrySearch.Search(rows,source,variants,p),original,cap,"default oracle");
        Check(SimilarityGeometrySearch.Search(rows,source,variants,p with{PreferTransformedHypotheses=true}),transformed,cap,"preferred oracle");
    }
    // Disable one metric and test the full numerical range boundary.
    foreach(var p in new[]{new SimilarityGeometryQueryPolicy(0,null,64),new SimilarityGeometryQueryPolicy(null,255,64)})
    {
        var a=Reference(rows,source,variants,p);var b=Reference(rows,source,variants,p with{PreferTransformedHypotheses=true});
        Check(SimilarityGeometrySearch.Search(rows,source,variants,p),a,64,"explicit metric oracle");
        Check(SimilarityGeometrySearch.Search(rows,source,variants,p with{PreferTransformedHypotheses=true}),b,64,"explicit metric preferred");
        Require(a.Length==b.Length,"metric candidate count");
    }
    writer.WriteStartObject();writer.WriteNumber("rows",n);writer.WriteString("distribution",distribution);
    writer.WriteNumber("match_count",original.Length);writer.WriteNumber("eligible_transformed",transformed.Count(x=>x.HypothesisId!=0));writer.WriteStartArray("measurements");
    // Three alternating runs after exact oracle checks. Timings exclude
    // input generation and full-sort oracle allocations.
    for(int rep=0;rep<3;rep++)
    foreach(int mode in rep%2==0?new[]{0,1,2}:new[]{2,1,0})
    {
        var run=Timed(()=>mode==0?LegacyGeometrySearch.Search(rows,source,variants,policy):
            SimilarityGeometrySearch.Search(rows,source,variants,policy with{PreferTransformedHypotheses=mode==2}));
        Check(run.result,mode==2?transformed:original,limit,"timed parity");
        writer.WriteStartObject();writer.WriteString("mode",mode==0?"legacy":mode==1?"default":"prefer");writer.WriteNumber("rep",rep);
        writer.WriteNumber("ms",run.ms);writer.WriteNumber("allocated_bytes",run.bytes);writer.WriteEndObject();
    }
    writer.WriteEndArray();writer.WriteEndObject();cells++;
}
writer.WriteEndArray();
bool cancelled=false,one=false,order=false;
var zero=new SimilarityFingerprint(0,0,0,0,0,0);
var tiny=new[]{new SimilarityCandidateRow(1,1,zero),new SimilarityCandidateRow(2,1,zero)};
var testPolicy=new SimilarityGeometryQueryPolicy(0,0,1){PreferTransformedHypotheses=true};
using(var c=new CancellationTokenSource()){c.Cancel();try{SimilarityGeometrySearch.Search(tiny,1,[zero],testPolicy,c.Token);}catch(OperationCanceledException){cancelled=true;}}
one=SimilarityGeometrySearch.Search(tiny,1,[zero],testPolicy).Candidates.Single().HypothesisId==0;
try{SimilarityGeometrySearch.Search(tiny.Reverse().ToArray(),1,[zero],testPolicy);}catch(ArgumentException){order=true;}
Require(cancelled&&one&&order,"pre-cancel, single original, unordered guard");
writer.WriteNumber("cases_count",cells);writer.WriteBoolean("pre_cancel",cancelled);writer.WriteBoolean("single_identity",one);writer.WriteBoolean("unordered_rejected",order);writer.WriteEndObject();writer.Flush();
Console.WriteLine("[similarity-843-geometry-preference] PASS eight scales/distributions, default/legacy/full-sort parity, bounded caps, guards and counts");
