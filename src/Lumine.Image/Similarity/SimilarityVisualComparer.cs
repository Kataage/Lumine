using Lumine.Core.Similarity;

namespace Lumine.Image.Similarity;

// Per-pair diagnostic only; not persisted and not part of descriptor v1.
// White-composited RGB and opacity mean in each of 32x32 normalized cells.
// Owns its private array; no mutable grid escapes through the public API.
public sealed class SimilarityRasterGrid
{
    public const int Side=32;
    private readonly double[] _cells;
    internal SimilarityRasterGrid(double[] ownedCells)
    {
        if(ownedCells.Length!=Side*Side*4)throw new ArgumentException("Invalid grid size.",nameof(ownedCells));
        _cells=ownedCells;
    }
    internal double At(int x,int y,int channel)=>_cells[(y*Side+x)*4+channel];
}

// All RGB/alpha differences are in 0..255 units, lower means closer at
// this resolution. Coordinates refer to normalized, not original pixels.
// Zero means coarse evidence agrees, NOT equality of underlying pixels.
public sealed record SimilarityLocalDifference(
    double MeanWhiteRgb,double MaxWhiteRgb,double TopFourMeanWhiteRgb,
    double MaxAlpha,double MaxBlackRgb,int WorstCellX,int WorstCellY);

public sealed record SimilarityVisualEvidence(
    int LeftWidth,int LeftHeight,int RightWidth,int RightHeight,
    SimilarityDistances Distances,SimilarityLocalDifference Local,
    bool NormalizedRasterDigestMatches);

// Not an equality classification, derivative direction, registration,
// or calibrated probability. No hidden threshold; expose the evidence.
public static class SimilarityVisualComparer
{
    public static SimilarityVisualEvidence Compare(SimilarityExtractionResult a,SimilarityExtractionResult b,
        CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(a);ArgumentNullException.ThrowIfNull(b);
        token.ThrowIfCancellationRequested();
        if(a.Status!=SimilarityExtractionStatus.Ready||b.Status!=SimilarityExtractionStatus.Ready||
            a.Fingerprint is not { } af||b.Fingerprint is not { } bf||
            a.DetailedGrid is not { } ag||b.DetailedGrid is not { } bg||
            a.RasterSha256 is null||b.RasterSha256 is null)
            throw new ArgumentException("Both sources require successful detailed extraction.");
        var local=CompareGrids(ag,bg,token);
        return new(a.Width,a.Height,b.Width,b.Height,SimilarityCandidateSearch.Distances(af,bf),local,
            a.Width==b.Width&&a.Height==b.Height&&string.Equals(a.RasterSha256,b.RasterSha256,StringComparison.Ordinal));
    }

    internal static SimilarityLocalDifference CompareGrids(SimilarityRasterGrid ag,SimilarityRasterGrid bg,
        CancellationToken token)
    {
        const int side=SimilarityRasterGrid.Side;
        double sum=0,max=0,alphaMax=0,blackMax=0;
        Span<double> top=stackalloc double[4];top.Clear();
        int worstX=0,worstY=0;
        for(int y=0;y<side;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<side;x++)
            {
                double r=ag.At(x,y,0)-bg.At(x,y,0),g=ag.At(x,y,1)-bg.At(x,y,1),
                    bdiff=ag.At(x,y,2)-bg.At(x,y,2);
                double white=(Math.Abs(r)+Math.Abs(g)+Math.Abs(bdiff))/3;
                double alphaDelta=255*(ag.At(x,y,3)-bg.At(x,y,3));
                double black=(Math.Abs(r+alphaDelta)+Math.Abs(g+alphaDelta)+Math.Abs(bdiff+alphaDelta))/3;
                sum+=white;
                if(white>max){max=white;worstX=x;worstY=y;}
                alphaMax=Math.Max(alphaMax,Math.Abs(alphaDelta));
                blackMax=Math.Max(blackMax,black);
                for(int i=0;i<top.Length;i++)
                {
                    if(white<=top[i])continue;
                    double displaced=top[i];top[i]=white;white=displaced;
                }
            }
        }
        token.ThrowIfCancellationRequested();
        return new(sum/(side*side),max,(top[0]+top[1]+top[2]+top[3])/4,
            alphaMax,blackMax,worstX,worstY);
    }
}
