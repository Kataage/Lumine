namespace Lumine.Image.Similarity;

public sealed record SimilarityRegistrationLocal(double Overlap,double AlphaLossLeft,double AlphaLossRight,
    double MeanWhiteRgb,double MaxWhiteRgb,double TopFourMeanWhiteRgb);

// Displacement applies to the right raster. The runner-up is local to the
// bounded refinement search, not proof of a unique alignment.
public sealed record SimilarityRegistrationEvidence(int ShiftX,int ShiftY,double Objective,
    double? RunnerUpObjective,bool AtSearchBoundary,bool ExactObjectiveTie,
    SimilarityRegistrationLocal Unregistered,SimilarityRegistrationLocal Registered,
    int CoarseStride,int FineStride);

// Immutable, in-memory only, normalized full-resolution RGBA captured from
// the existing guarded stripes. Never created for legacy/default analysis.
public sealed class SimilarityRegistrationRaster
{
    public const long MaximumPixels=8_000_000;
    internal byte[] Pixels { get; }
    public int Width { get; }
    public int Height { get; }
    public int ByteCount=>Pixels.Length;
    internal SimilarityRegistrationRaster(int width,int height,byte[] pixels)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        if(width<32||height<32||(long)width*height>MaximumPixels||pixels.LongLength!=(long)width*height*4)
            throw new ArgumentException("Invalid bounded registration raster.");
        Width=width;Height=height;Pixels=pixels;
    }
}

// Explicit selected-pair evidence only. No descriptor, rank, classification,
// persisted raster or automatic library work.
public static class SimilarityRegistrationComparer
{
    public const int MaximumShift = 24;

    private readonly record struct Candidate(double Cost,int X,int Y)
    {
        public bool BetterThan(Candidate b) => Cost<b.Cost ||
            Cost==b.Cost && (Math.Abs(X)+Math.Abs(Y)<Math.Abs(b.X)+Math.Abs(b.Y) ||
                Math.Abs(X)+Math.Abs(Y)==Math.Abs(b.X)+Math.Abs(b.Y) &&
                (Y<b.Y || Y==b.Y && X<b.X));
    }

    public static SimilarityRegistrationEvidence Compare(SimilarityRegistrationRaster left,SimilarityRegistrationRaster right,CancellationToken token=default)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        if(left.Width!=right.Width||left.Height!=right.Height)
            throw new ArgumentException("Position registration requires identical canvas dimensions.",nameof(right));
        return CompareCore(left.Pixels,right.Pixels,left.Width,left.Height,token);
    }

    private static SimilarityRegistrationEvidence CompareCore(byte[] left,byte[] right,int width,int height,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long pixels=(long)width*height;
        if(width<32||height<32||pixels>SimilarityRegistrationRaster.MaximumPixels||left.LongLength!=pixels*4||right.LongLength!=pixels*4)
            throw new ArgumentException("Same-canvas raw alignment input exceeds bounded raster contract.");
        int cs=Math.Max(6,(int)Math.Ceiling(Math.Sqrt(pixels/60000d)));
        int fs=Math.Max(4,(int)Math.Ceiling(Math.Sqrt(pixels/100000d)));
        var coarse=new Candidate(double.PositiveInfinity,0,0);
        for(int dx=-MaximumShift;dx<=MaximumShift;dx+=4)
            for(int dy=-MaximumShift;dy<=MaximumShift;dy+=4)
            {
                token.ThrowIfCancellationRequested();
                var c=new Candidate(Cost(left,right,width,height,dx,dy,cs,token),dx,dy);
                if(c.BetterThan(coarse))coarse=c;
            }
        var best=new Candidate(double.PositiveInfinity,0,0);
        var second=new Candidate(double.PositiveInfinity,0,0);
        for(int dx=Math.Max(-MaximumShift,coarse.X-3);dx<=Math.Min(MaximumShift,coarse.X+3);dx++)
            for(int dy=Math.Max(-MaximumShift,coarse.Y-3);dy<=Math.Min(MaximumShift,coarse.Y+3);dy++)
            {
                token.ThrowIfCancellationRequested();
                var c=new Candidate(Cost(left,right,width,height,dx,dy,fs,token),dx,dy);
                if(c.BetterThan(best)){second=best;best=c;}
                else if(c.BetterThan(second))second=c;
            }
        if(!double.IsFinite(best.Cost))throw new InvalidDataException("No bounded registration candidate.");
        var unregistered=LocalStats(left,right,width,height,0,0,token);
        var registered=LocalStats(left,right,width,height,best.X,best.Y,token);
        bool boundary=Math.Abs(best.X)==MaximumShift||Math.Abs(best.Y)==MaximumShift||
            !HasOverlap(width,height,best.X+Math.Sign(best.X),best.Y+Math.Sign(best.Y));
        return new(best.X,best.Y,best.Cost,double.IsFinite(second.Cost)?second.Cost:null,
            boundary,double.IsFinite(second.Cost)&&second.Cost==best.Cost,unregistered,registered,cs,fs);
    }
    private static (int X0,int X1,int Y0,int Y1) Bounds(int w,int h,int dx,int dy)=>
        (Math.Max(0,dx),Math.Min(w,w+dx),Math.Max(0,dy),Math.Min(h,h+dy));
    private static bool HasOverlap(int w,int h,int dx,int dy)
    {
        var b=Bounds(w,h,dx,dy);
        return b.X1>b.X0&&b.Y1>b.Y0&&(long)(b.X1-b.X0)*(b.Y1-b.Y0)*100 >= (long)w*h*95;
    }
    private static (double White,double Black,int Alpha,int MaxAlpha) Delta(byte[] a,int i,byte[] b,int j)
    {
        int x=a[i+3],y=b[j+3],wh=0,bl=0;
        for(int c=0;c<3;c++)
        {
            int u=a[i+c]*x,v=b[j+c]*y;
            bl+=Math.Abs(u-v);
            wh+=Math.Abs(u+(255-x)*255-v-(255-y)*255);
        }
        return (wh/765d,bl/765d,Math.Abs(x-y),Math.Max(x,y));
    }
    private static double Cost(byte[] left,byte[] right,int w,int h,int dx,int dy,int stride,CancellationToken token)
    {
        if(!HasOverlap(w,h,dx,dy))return double.PositiveInfinity;
        var b=Bounds(w,h,dx,dy);double sum=0,weights=0;
        for(int y=b.Y0;y<b.Y1;y+=stride)
        {
            token.ThrowIfCancellationRequested();
            for(int x=b.X0;x<b.X1;x+=stride)
            {
                int i=(y*w+x)*4,j=((y-dy)*w+x-dx)*4;
                var d=Delta(left,i,right,j);
                double weight=d.MaxAlpha/255d;
                sum+=weight*Math.Min((d.White+d.Black+d.Alpha)/3,24);
                weights+=weight;
            }
        }
        return sum/Math.Max(1,weights);
    }
    private static SimilarityRegistrationLocal LocalStats(byte[] left,byte[] right,int w,int h,int dx,int dy,CancellationToken token)
    {
        var b=Bounds(w,h,dx,dy);long n=0,alphaA=0,alphaB=0,insideA=0,insideB=0;
        double all=0;double[] sums=new double[1024];int[] counts=new int[1024];
        for(int y=0;y<h;y++)
        {
            token.ThrowIfCancellationRequested();
            for(int x=0;x<w;x++)
            {
                int i=(y*w+x)*4;alphaA+=left[i+3];alphaB+=right[i+3];
                if(x<b.X0||x>=b.X1||y<b.Y0||y>=b.Y1)continue;
                int j=((y-dy)*w+x-dx)*4;
                insideA+=left[i+3];insideB+=right[j+3];
                var d=Delta(left,i,right,j);
                int c=(y*32/h)*32+x*32/w;
                counts[c]++;sums[c]+=d.White;all+=d.White;n++;
            }
        }
        var values=new List<double>(1024);
        for(int c=0;c<1024;c++)if(counts[c]>0)values.Add(sums[c]/counts[c]);
        values.Sort();
        return new(n/(double)((long)w*h),1-insideA/(double)Math.Max(1,alphaA),
            1-insideB/(double)Math.Max(1,alphaB),all/Math.Max(1,n),values[^1],
            values.Skip(Math.Max(0,values.Count-4)).Average());
    }
}
