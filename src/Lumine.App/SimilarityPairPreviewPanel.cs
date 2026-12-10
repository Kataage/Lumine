using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
using Lumine.Image.Similarity;

namespace Lumine.App;

// UI-thread owned, two bitmaps maximum in active display. A previous pair
// is detached and fenced before new bitmap allocation. Never dispose a
// bitmap while composition may still be using it.
internal sealed class SimilarityPairPreviewPanel
{
    private readonly Avalonia.Controls.Image _left=new(){Height=220,Stretch=Stretch.Uniform};
    private readonly Avalonia.Controls.Image _right=new(){Height=220,Stretch=Stretch.Uniform};
    private readonly TextBlock _caption=new(){TextWrapping=TextWrapping.Wrap};
    private readonly Grid _grid=new(){ColumnDefinitions=new ColumnDefinitions("*,*")};
    private readonly StackPanel _root=new(){Spacing=4,IsVisible=false};
    private WriteableBitmap? _leftBitmap,_rightBitmap;
    private Compositor? _compositor;
    private Task _release=Task.CompletedTask;
    // Keep at most one failed retired pair alive rather than releasing
    // renderer-owned memory without a fence. No new preview after failure.
    private WriteableBitmap? _unfencedLeft,_unfencedRight;

    internal SimilarityPairPreviewPanel()
    {
        AutomationProperties.SetName(_left,"検索元画像プレビュー");
        AutomationProperties.SetName(_right,"候補画像プレビュー");
        var left=Pane("検索元画像",_left);var right=Pane("候補画像",_right);
        Grid.SetColumn(right,1);_grid.Children.Add(left);_grid.Children.Add(right);
        _root.Children.Add(_grid);_root.Children.Add(_caption);
    }

    internal Control Control=>_root;

    private static StackPanel Pane(string title,Avalonia.Controls.Image image)
    {
        var panel=new StackPanel{Spacing=3,Margin=new Thickness(3)};
        panel.Children.Add(new TextBlock{Text=title});
        panel.Children.Add(new Border{Background=Brushes.DimGray,Child=image});
        return panel;
    }

    internal void Clear()
    {
        var left=_leftBitmap;var right=_rightBitmap;
        _leftBitmap=null;_rightBitmap=null;
        _left.Source=null;_right.Source=null;_root.IsVisible=false;_caption.Text="";
        if(left is null&&right is null)return;
        // ShowAsync always drains a preceding release before mounting.
        if(_compositor is null){left?.Dispose();right?.Dispose();return;}
        try
        {
            var batch=_compositor.RequestCompositionBatchCommitAsync();
            _release=ReleaseAfterAsync(left,right,batch.Rendered);
        }
        catch(Exception ex)
        {
            _unfencedLeft=left;_unfencedRight=right;
            _release=Task.FromException(ex);
        }
    }

    private async Task ReleaseAfterAsync(WriteableBitmap? left,WriteableBitmap? right,Task rendered)
    {
        try{await rendered;left?.Dispose();right?.Dispose();}
        catch{_unfencedLeft=left;_unfencedRight=right;throw;}
    }

    internal Task DrainAsync()=>_release;

    internal async Task ShowAsync(SimilarityPreviewPair pair,CancellationToken token)
    {
        Clear();await DrainAsync();token.ThrowIfCancellationRequested();
        // The root is mounted before assigning pixels so that its compositor
        // is the same one used for retirement (as in Inspector preview).
        _compositor=ElementComposition.GetElementVisual(_root)?.Compositor
            ??ElementComposition.GetElementVisual(_grid)?.Compositor;
        if(_compositor is null)throw new InvalidOperationException("Preview composition unavailable.");
        WriteableBitmap? left=null,right=null;
        try
        {
            left=CreateBitmap(pair.Left);right=CreateBitmap(pair.Right);
            token.ThrowIfCancellationRequested();
            _leftBitmap=left;_rightBitmap=right;left=null;right=null;
            _left.Source=_leftBitmap;_right.Source=_rightBitmap;
            _caption.Text=$"縮小プレビュー {pair.Left.Width}×{pair.Left.Height} / {pair.Right.Width}×{pair.Right.Height}。元解像度・画素単位の確認ではありません。";
            _root.IsVisible=true;
        }
        finally{left?.Dispose();right?.Dispose();}
    }

    private static WriteableBitmap CreateBitmap(SimilarityPreviewRaster raster)
    {
        var bitmap=new WriteableBitmap(new PixelSize(raster.Width,raster.Height),new Vector(96,96),
            PixelFormat.Bgra8888,AlphaFormat.Premul);
        try
        {
            using var frame=bitmap.Lock();
            byte[] row=new byte[raster.Width*4];
            for(int y=0;y<raster.Height;y++)
            {
                raster.CopyRowTo(y,row);
                Marshal.Copy(row,0,IntPtr.Add(frame.Address,y*frame.RowBytes),row.Length);
            }
            return bitmap;
        }
        catch{bitmap.Dispose();throw;}
    }
}
