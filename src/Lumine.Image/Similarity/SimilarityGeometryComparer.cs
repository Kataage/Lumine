using Lumine.Core.Similarity;

namespace Lumine.Image.Similarity;

// Hypotheses compare geometry, not provenance. "Left" and "Right" are
// presentation roles, never a claim about which file was made first.
// Crop coordinates are normalized cells of the transformed input.
public enum SimilarityGeometryKind { RotateMirror, CropLeft, CropRight }

public sealed record SimilarityGeometryEvidence(
    SimilarityGeometryKind Kind,int ClockwiseQuarterTurns,bool MirrorAfterRotation,
    int CropX,int CropY,int CropSide,double RelativeAspectError,
    SimilarityLocalDifference Local);

// Explicit selected-pair analysis. No extra decode per hypothesis, no
// persistent transformed index, no automatic classification or threshold.
// Return all hypotheses in fixed order rather than inventing a confidence
// score. The caller must display direct comparison alongside hypotheses.
public static class SimilarityGeometryComparer
{
    private const int Side=SimilarityRasterGrid.Side;
    public const int HypothesisCount=26;
    public static IReadOnlyList<SimilarityGeometryEvidence> Compare(
        SimilarityExtractionResult left,SimilarityExtractionResult right,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(left);ArgumentNullException.ThrowIfNull(right);
        token.ThrowIfCancellationRequested();
        if(left.Status!=SimilarityExtractionStatus.Ready||right.Status!=SimilarityExtractionStatus.Ready||
            left.DetailedGrid is not { } a||right.DetailedGrid is not { } b||
            left.Width<=0||left.Height<=0||right.Width<=0||right.Height<=0)
            throw new ArgumentException("Both sources require successful detailed extraction.");
        double aspectA=left.Width/(double)left.Height,aspectB=right.Width/(double)right.Height;
        var rows=new List<SimilarityGeometryEvidence>(HypothesisCount);
        for(int turn=0;turn<4;turn++)
        for(int mirror=0;mirror<2;mirror++)
        {
            token.ThrowIfCancellationRequested();
            var transformed=Transform(a,turn,mirror!=0,token);
            rows.Add(new(SimilarityGeometryKind.RotateMirror,turn,mirror!=0,0,0,Side,
                AspectError((turn&1)==0?aspectA:1/aspectA,aspectB),
                SimilarityVisualComparer.CompareGrids(transformed,b,token)));
        }
        // Nine fixed 75%-by-75% windows on each side. Compare both
        // directions explicitly; never infer derivation from the direction
        // of a lower difference. No combined crop+rotate search.
        foreach(bool cropLeft in new[]{true,false})
        for(int y=0;y<=8;y+=4)
        for(int x=0;x<=8;x+=4)
        {
            token.ThrowIfCancellationRequested();
            var cropped=Crop(cropLeft?a:b,x,y,24,token);
            // Difference coordinates always describe the output grid.
            rows.Add(new(cropLeft?SimilarityGeometryKind.CropLeft:SimilarityGeometryKind.CropRight,
                0,false,x,y,24,AspectError(aspectA,aspectB),
                cropLeft?SimilarityVisualComparer.CompareGrids(cropped,b,token):
                    SimilarityVisualComparer.CompareGrids(a,cropped,token)));
        }
        token.ThrowIfCancellationRequested();
        return rows.AsReadOnly();
    }

    // ID 0 = exact original frequency descriptor. IDs 1..7 = D4
    // alternatives (turn*2+mirror), IDs 8..16 = 75% crop, row-major
    // offsets 0/4/8. Only query-side variants; no reverse crop guarantee.
    // The D64 fields of variants are unused, never compared.
    public static IReadOnlyList<SimilarityFingerprint> BuildQueryVariants(
        SimilarityExtractionResult source,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(source);
        token.ThrowIfCancellationRequested();
        if(source.Status!=SimilarityExtractionStatus.Ready||source.DetailedGrid is not { } grid||
            source.Fingerprint is not { } original)
            throw new ArgumentException("Detailed query extraction required.",nameof(source));
        var variants=new List<SimilarityFingerprint>(17){original};
        SimilarityFingerprint Describe(SimilarityRasterGrid g)
        {
            token.ThrowIfCancellationRequested();
            double[] gray=new double[Side*Side];
            for(int y=0;y<Side;y++)for(int x=0;x<Side;x++)
                gray[y*Side+x]=.2126*g.At(x,y,0)+.7152*g.At(x,y,1)+.0722*g.At(x,y,2);
            return SimilarityImageExtractor.DescribeFrequency(gray);
        }
        for(int turn=0;turn<4;turn++)for(int mirror=0;mirror<2;mirror++)
            if(turn!=0||mirror!=0)variants.Add(Describe(Transform(grid,turn,mirror!=0,token)));
        for(int y=0;y<=8;y+=4)for(int x=0;x<=8;x+=4)
            variants.Add(Describe(Crop(grid,x,y,24,token)));
        token.ThrowIfCancellationRequested();
        return variants.AsReadOnly();
    }

    private static double AspectError(double a,double b)=>1-Math.Min(a,b)/Math.Max(a,b);

    private static SimilarityRasterGrid Transform(SimilarityRasterGrid source,int turn,bool mirror,CancellationToken token)
    {
        double[] cells=new double[Side*Side*4];
        for(int y=0;y<Side;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<Side;x++)
            {
                int u=mirror?Side-1-x:x;
                var (sx,sy)=turn switch
                {
                    0=>(u,y),1=>(y,Side-1-u),2=>(Side-1-u,Side-1-y),3=>(Side-1-y,u),
                    _=>throw new ArgumentOutOfRangeException(nameof(turn))
                };
                for(int ch=0;ch<4;ch++)cells[(y*Side+x)*4+ch]=source.At(sx,sy,ch);
            }
        }
        return new(cells);
    }

    // Area rebin of coarse RGB/alpha samples. This is not a full-resolution
    // crop or registration and cannot recover lost within-cell detail.
    private static SimilarityRasterGrid Crop(SimilarityRasterGrid source,int left,int top,int width,CancellationToken token)
    {
        double[] cells=new double[Side*Side*4];
        double step=width/(double)Side;
        for(int y=0;y<Side;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<Side;x++)
            {
                double x0=left+x*step,x1=left+(x+1)*step,y0=top+y*step,y1=top+(y+1)*step;
                for(int sy=(int)Math.Floor(y0);sy<Math.Ceiling(y1);sy++)
                for(int sx=(int)Math.Floor(x0);sx<Math.Ceiling(x1);sx++)
                {
                    double area=Math.Max(0,Math.Min(x1,sx+1)-Math.Max(x0,sx))*
                        Math.Max(0,Math.Min(y1,sy+1)-Math.Max(y0,sy));
                    if(area<=0)continue;
                    for(int ch=0;ch<4;ch++)cells[(y*Side+x)*4+ch]+=source.At(sx,sy,ch)*area/(step*step);
                }
            }
        }
        return new(cells);
    }
}
