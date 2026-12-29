using System.Numerics;
using System.Runtime.CompilerServices;

namespace Lumine.Core.Similarity;

public readonly record struct SimilarityGeometryQueryPolicy(int? P63Radius,int? P255Radius,int Limit)
{
    // Presentation-only: prioritize candidates whose existing best hypothesis
    // is transformed. Eligibility, best hypothesis and count stay unchanged.
    public bool PreferTransformedHypotheses {get;init;}
}
public readonly record struct SimilarityGeometryCandidate(long AssetId,long SourceRevision,
    int HypothesisId,int P63Distance,int P255Distance,int NormalizedRank,int MatchedMetrics);
public sealed record SimilarityGeometrySearchResult(long MatchCount,IReadOnlyList<SimilarityGeometryCandidate> Candidates)
{
    public long SkippedCount {get;init;}
    public bool HasMore=>MatchCount>SkippedCount+Candidates.Count;
    public SimilarityGeometryCandidate? NextAfter=>HasMore&&Candidates.Count!=0?Candidates[^1]:null;
}

// Single scan, union of query-side frequency hypotheses. No D64 comparison
// because the transformed 32x32 grid does not preserve the original 9x8 bins.
// Candidate count is distinct assets, not number of matched hypotheses.
public static class SimilarityGeometrySearch
{
    public const int MaxHypotheses=17;
    private const int Scale=63*255;
    public static SimilarityGeometrySearchResult Search(ReadOnlySpan<SimilarityCandidateRow> rows,
        long queryId,ReadOnlySpan<SimilarityFingerprint> variants,SimilarityGeometryQueryPolicy policy,
        CancellationToken token=default)=>Search(rows,queryId,variants,policy,null,token);

    public static SimilarityGeometrySearchResult Search(ReadOnlySpan<SimilarityCandidateRow> rows,
        long queryId,ReadOnlySpan<SimilarityFingerprint> variants,SimilarityGeometryQueryPolicy policy,
        SimilarityGeometryCandidate? after,CancellationToken token=default)=>
        after is { } cursor?Scan<SimilarityAfterPage>(rows,queryId,variants,policy,cursor,token):
            Scan<SimilarityFirstPage>(rows,queryId,variants,policy,default,token);

    private static SimilarityGeometrySearchResult Scan<TPage>(ReadOnlySpan<SimilarityCandidateRow> rows,
        long queryId,ReadOnlySpan<SimilarityFingerprint> variants,SimilarityGeometryQueryPolicy policy,
        SimilarityGeometryCandidate after,CancellationToken token) where TPage:struct
    {
        token.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(queryId);
        if(rows.Length>SimilarityCandidateSearch.MaxRows)throw new ArgumentOutOfRangeException(nameof(rows));
        if(variants.Length is <1 or >MaxHypotheses)throw new ArgumentOutOfRangeException(nameof(variants));
        if(policy.Limit is <1 or >SimilarityCandidateSearch.MaxResults||
            policy.P63Radius is <0 or >63||policy.P255Radius is <0 or >255||
            (policy.P63Radius is null&&policy.P255Radius is null))
            throw new ArgumentOutOfRangeException(nameof(policy));
        foreach(var v in variants)if(!v.IsCanonical)throw new ArgumentException("Noncanonical hypothesis.",nameof(variants));
        // Valid distances are nonnegative; -1 represents a disabled metric.
        int radiusP=policy.P63Radius??-1, radiusQ=policy.P255Radius??-1;
        bool preferTransformed=policy.PreferTransformedHypotheses;
        var queue=new PriorityQueue<SimilarityGeometryCandidate,(int,int,int,int,long)>(policy.Limit);
        long last=0,count=0,skipped=0;
        bool hasCursor=typeof(TPage)==typeof(SimilarityAfterPage);
        bool cursorFound=!hasCursor;
        var afterPriority=hasCursor?Priority(after,preferTransformed):default;
        for(int i=0;i<rows.Length;i++)
        {
            if((i&255)==0)token.ThrowIfCancellationRequested();
            var row=rows[i];
            if(row.AssetId<=last||row.SourceRevision<=0||!row.Fingerprint.IsCanonical)
                throw new ArgumentException("Invalid ordered candidate rows.",nameof(rows));
            last=row.AssetId;
            if(row.AssetId==queryId)continue;
            var h=row.Fingerprint;
            SimilarityGeometryCandidate best=default;
            (int,int,int,int) bestKey=(int.MaxValue,int.MaxValue,int.MaxValue,int.MaxValue);
            for(int j=0;j<variants.Length;j++)
            {
                var v=variants[j];
                int p=BitOperations.PopCount(h.P63^v.P63);
                int q=BitOperations.PopCount(h.P255A^v.P255A)+BitOperations.PopCount(h.P255B^v.P255B)+
                    BitOperations.PopCount(h.P255C^v.P255C)+BitOperations.PopCount(h.P255D^v.P255D);
                int mask=(p<=radiusP?1:0)|(q<=radiusQ?2:0);
                if(mask==0)continue;
                int rank=Math.Min((mask&1)!=0?p*(Scale/63):int.MaxValue,(mask&2)!=0?q*(Scale/255):int.MaxValue);
                var key=(rank,q,p,j);
                if(key.CompareTo(bestKey)>=0)continue;
                bestKey=key;best=new(row.AssetId,row.SourceRevision,j,p,q,rank,mask);
            }
            if(best.MatchedMetrics==0)continue;
            count++;
            // Every normalized rank is in [0, Scale]. A single disjoint
            // rank interval gives the optional transformed-first ordering
            // without changing candidate evidence, best-hypothesis selection,
            // default ordering, heap size, or the distinct match count.
            var priority=Priority(best,preferTransformed);
            if(hasCursor&&priority.CompareTo(afterPriority)>=0)
            {
                skipped++;
                if(best==after)cursorFound=true;
                continue;
            }
            if(queue.Count<policy.Limit)queue.Enqueue(best,priority);
            else if(queue.TryPeek(out _,out var worst)&&priority.CompareTo(worst)>0)
            {queue.Dequeue();queue.Enqueue(best,priority);}
        }
        token.ThrowIfCancellationRequested();
        if(!cursorFound)throw new InvalidOperationException("Geometry page cursor is no longer eligible.");
        var result=new SimilarityGeometryCandidate[queue.Count];
        for(int i=result.Length-1;i>=0;i--)result[i]=queue.Dequeue();
        return new(count,Array.AsReadOnly(result)){SkippedCount=skipped};
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int,int,int,int,long) Priority(SimilarityGeometryCandidate candidate,bool preferTransformed)
    {
        int presentationRank=candidate.NormalizedRank+
            (preferTransformed&&candidate.HypothesisId==0?Scale+1:0);
        return (-presentationRank,-candidate.P255Distance,-candidate.P63Distance,-candidate.HypothesisId,-candidate.AssetId);
    }
}
