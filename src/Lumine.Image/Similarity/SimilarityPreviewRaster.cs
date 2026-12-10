namespace Lumine.Image.Similarity;

// Presentation only. Bounded normalized raster sampled from the SAME
// decoded stripes as the comparison evidence. No cache or file writes.
// Premultiplied BGRA, suitable for a display bitmap, not an equality digest.
public sealed class SimilarityPreviewRaster
{
    public const int MaxDimension=512;
    private readonly byte[] _pixels;
    public int Width {get;}
    public int Height {get;}
    public int ByteCount=>_pixels.Length;
    internal SimilarityPreviewRaster(int width,int height,byte[] pixels)
    {
        if(width is <1 or >MaxDimension||height is <1 or >MaxDimension||
            pixels.Length!=checked(width*height*4))throw new ArgumentException("Invalid preview dimensions.");
        Width=width;Height=height;_pixels=pixels;
    }
    public void CopyRowTo(int row,Span<byte> destination)
    {
        if(row<0||row>=Height)throw new ArgumentOutOfRangeException(nameof(row));
        if(destination.Length!=Width*4)throw new ArgumentException("Invalid destination row.",nameof(destination));
        _pixels.AsSpan(row*Width*4,Width*4).CopyTo(destination);
    }
}

// Deterministic nearest-center downsample: no upscale, preserves aspect
// ratio to integer rounding. Not a high-quality zoom or local-detail view.
internal sealed class SimilarityPreviewBuilder
{
    private readonly int _sourceWidth,_sourceHeight,_width,_height;
    private readonly byte[] _pixels;
    private int _nextSourceRow,_nextOutputRow;
    internal SimilarityPreviewBuilder(int width,int height)
    {
        _sourceWidth=width;_sourceHeight=height;
        int longest=Math.Max(width,height);
        _width=longest<=SimilarityPreviewRaster.MaxDimension?width:
            Math.Max(1,(int)((long)width*SimilarityPreviewRaster.MaxDimension/longest));
        _height=longest<=SimilarityPreviewRaster.MaxDimension?height:
            Math.Max(1,(int)((long)height*SimilarityPreviewRaster.MaxDimension/longest));
        _pixels=new byte[checked(_width*_height*4)];
    }

    private static int Sample(int i,int length,int target)=>(int)(((2L*i+1)*length)/(2L*target));
    internal void AddRow(int y,ReadOnlySpan<byte> rgba)
    {
        if(y!=_nextSourceRow++||y>=_sourceHeight||rgba.Length!=_sourceWidth*4)
            throw new InvalidDataException("Preview source row sequence mismatch.");
        if(_nextOutputRow>=_height||y!=Sample(_nextOutputRow,_sourceHeight,_height))return;
        int dest=_nextOutputRow*_width*4;
        for(int x=0;x<_width;x++)
        {
            int src=Sample(x,_sourceWidth,_width)*4;
            int a=rgba[src+3];
            _pixels[dest++]=(byte)((rgba[src+2]*a+127)/255);
            _pixels[dest++]=(byte)((rgba[src+1]*a+127)/255);
            _pixels[dest++]=(byte)((rgba[src]*a+127)/255);
            _pixels[dest++]=(byte)a;
        }
        _nextOutputRow++;
    }
    internal SimilarityPreviewRaster Finish()
    {
        if(_nextSourceRow!=_sourceHeight||_nextOutputRow!=_height)
            throw new InvalidDataException("Incomplete preview raster.");
        return new(_width,_height,_pixels);
    }
}
