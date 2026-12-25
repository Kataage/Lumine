using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Lumine.Core;
using Lumine.Image;
using Lumine.Similarity.RegistrationScreen;

if(!OperatingSystem.IsWindows()||System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Windows NativeAOT required.");
if(args.Length!=4)throw new ArgumentException("doublefree fixture, xcvg fixture, reference, output");
string[] roots=[Path.GetFullPath(args[0]),Path.GetFullPath(args[1])];
string reference=Path.GetFullPath(args[2]),output=Path.GetFullPath(args[3]);
const string ReferenceSha="15e05da0692823cf42ba0823e6876188cf54b196cea4ea5d9c710b05a26d3cb2";
string[] pins=["0e5d392bef0b77595f79a813ce68416b39e3363065ffea2b2399b7821944317a",
    "dbcb0b362f399a6ed1766dec53bd15a92da16952c46b77ca240367f36d8b9b79"];
static void Require(bool x,string reason){if(!x)throw new InvalidDataException(reason);}
static string Hash(string file){using var s=File.OpenRead(file);return Convert.ToHexStringLower(SHA256.HashData(s));}
Require(Hash(reference)==ReferenceSha,"reference pin mismatch");
VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
Require(VipsRuntimePolicy.IsProcessLifetimePinned,"Windows decoder must be pinned");
using var expected=JsonDocument.Parse(File.ReadAllBytes(reference));
using var oracle0=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(roots[0],"oracle.json")));
using var oracle1=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(roots[1],"oracle.json")));
JsonElement[] oracles=[oracle0.RootElement,oracle1.RootElement];
for(int i=0;i<2;i++)Require(Hash(Path.Combine(roots[i],"oracle.json"))==pins[i],"oracle pin mismatch");
using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(10));
var token=timeout.Token;
int failures=0,rows=0;

async Task<(byte[] Bytes,int W,int H)> Decode(string root,JsonElement oracle,string id)
{
    var p=oracle.GetProperty("images").GetProperty(id);
    string rel=p.GetProperty("path").GetString()!;
    Require(rel=="calibration/"+id+".png"&&System.Text.RegularExpressions.Regex.IsMatch(id,"^[a-z0-9-]+$"),"unexpected fixture path");
    string path=Path.Combine(root,rel);
    string hash=p.GetProperty("sha256").GetString()!;
    using var guard=File.OpenRead(path);
    Require(Convert.ToHexStringLower(await SHA256.HashDataAsync(guard,token))==hash,"source byte mismatch");
    guard.Position=0;
    var identity=FileSourceIdentityProbe.ReadFast(guard,token);
    Require(identity is {IsFastIdentity:true},"fast source identity unavailable");
    var info=new FileInfo(path);
    using var prepared=await FullResolutionDecoder.PrepareAsync(
        new FullResolutionSource(path,info.Length,info.LastWriteTimeUtc.Ticks,identity!.Value),token);
    int w=prepared.Info.Width,h=prepared.Info.Height;
    Require((long)w*h<=BoundedRegistration.MaximumPixels&&w>=32&&h>=32,"decoded raster outside screen");
    var bytes=new byte[checked(w*h*4)];int next=0;
    await FullResolutionDecoder.DecodePreparedAsync(prepared,BoundedRegistration.MaximumPixels*4,stripe=>
    {
        Require(stripe.Y==next&&stripe.Width==w&&stripe.RowBytes==w*4&&stripe.Height>0&&stripe.Height<=h-next,"stripe geometry");
        for(int y=0;y<stripe.Height;y++)
        {
            token.ThrowIfCancellationRequested();
            stripe.RgbaBytes.AsSpan(y*stripe.RowBytes,stripe.RowBytes).CopyTo(bytes.AsSpan((next+y)*w*4,w*4));
        }
        next+=stripe.Height;
    },stripeHeight:16,cancellationToken:token);
    Require(next==h,"incomplete decode");
    guard.Position=0;
    Require(Convert.ToHexStringLower(await SHA256.HashDataAsync(guard,token))==hash,"source mutated during decode");
    return (bytes,w,h);
}
static byte[] Shift(byte[] a,int w,int h,int dx)
{
    var b=new byte[a.Length];
    for(int y=0;y<h;y++)a.AsSpan(y*w*4,(w-dx)*4).CopyTo(b.AsSpan((y*w+dx)*4,(w-dx)*4));
    return b;
}
static byte[] Quantize(byte[] a)
{
    byte[] b=(byte[])a.Clone();
    for(int i=0;i<b.Length;i+=4)
        for(int c=0;c<3;c++)b[i+c]=(byte)Math.Min(255,((b[i+c]+8)/16)*16);
    return b;
}
await using var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None);
using var writer=new Utf8JsonWriter(file,new JsonWriterOptions{Indented=true});
writer.WriteStartObject();
writer.WriteBoolean("diagnostic_only",true);writer.WriteBoolean("rank_changed",false);
writer.WriteString("reference_sha256",ReferenceSha);
writer.WriteStartArray("rows");
int ds=0;
foreach(var data in expected.RootElement.EnumerateArray())
{
    string name=data.GetProperty("dataset").GetString()!;
    Require(name==(ds==0?"doublefree":"xcvg")&&data.GetProperty("oracle_sha256").GetString()==pins[ds],"reference dataset mismatch");
    var root=roots[ds];var oracle=oracles[ds];
    string? cur=null;byte[]? left=null;int w=0,h=0;
    foreach(var row in data.GetProperty("rows").EnumerateArray())
    {
        token.ThrowIfCancellationRequested();
        string id=row.GetProperty("base").GetString()!,candidate=row.GetProperty("candidate").GetString()!;
        if(cur!=id){var a=await Decode(root,oracle,id);left=a.Bytes;w=a.W;h=a.H;cur=id;}
        Require(left is not null,"missing base");
        byte[] right;
        if(candidate.EndsWith("-synthetic-shift8",StringComparison.Ordinal))right=Shift(left!,w,h,8);
        else if(candidate.EndsWith("-synthetic-shift16",StringComparison.Ordinal))right=Shift(left!,w,h,16);
        else if(candidate.EndsWith("-quantized",StringComparison.Ordinal))right=Quantize(left!);
        else
        {
            var b=await Decode(root,oracle,candidate);Require(b.W==w&&b.H==h,"reference canvas differs");
            right=b.Bytes;
        }
        var t=Stopwatch.StartNew();
        var result=BoundedRegistration.Compare(left!,right,w,h,token);
        t.Stop();
        var xy=row.GetProperty("expected_shift");
        bool matches=result.ShiftX==xy[0].GetInt32()&&result.ShiftY==xy[1].GetInt32()&&
            Math.Abs(result.Registered.TopFourMeanWhiteRgb-row.GetProperty("expected_top4").GetDouble())<.01&&
            Math.Abs(result.Registered.Overlap-row.GetProperty("expected_overlap").GetDouble())<1e-8;
        if(!matches)failures++;
        rows++;
        writer.WriteStartObject();writer.WriteString("dataset",name);writer.WriteString("base",id);writer.WriteString("candidate",candidate);
        writer.WriteString("label",row.GetProperty("label").GetString());writer.WriteBoolean("matches_reference",matches);
        WriteResult(writer,result,t.Elapsed.TotalMilliseconds);
        writer.WriteEndObject();
    }
    ds++;
}
writer.WriteEndArray();
writer.WriteNumber("rows_count",rows);writer.WriteNumber("reference_failures",failures);
Require(rows==89,"row count differs");
writer.WriteStartObject("large_20mb_decoded");
const int W=2400,H=2200;
var large=new byte[W*H*4];uint random=123456789;
for(int i=0;i<large.Length;i+=4)
{
    random^=random<<13;random^=random>>17;random^=random<<5;
    large[i]=(byte)random;large[i+1]=(byte)(random>>8);large[i+2]=(byte)(random>>16);large[i+3]=(byte)(random>>24);
}
var largeShift=Shift(large,W,H,8);
long alloc=GC.GetAllocatedBytesForCurrentThread();
var watch=Stopwatch.StartNew();
var big=BoundedRegistration.Compare(large,largeShift,W,H,token);watch.Stop();
long allocated=GC.GetAllocatedBytesForCurrentThread()-alloc;
bool largePass=big.ShiftX==-8&&big.ShiftY==0&&big.Registered.TopFourMeanWhiteRgb==0;
writer.WriteBoolean("pass",largePass);writer.WriteNumber("bytes_per_raster",large.Length);
writer.WriteNumber("allocated_working_bytes",allocated);writer.WriteNumber("process_peak_working_set",Process.GetCurrentProcess().PeakWorkingSet64);
WriteResult(writer,big,watch.Elapsed.TotalMilliseconds);writer.WriteEndObject();
bool cancel=false,over=false;
using(var c=new CancellationTokenSource()){c.Cancel();try{BoundedRegistration.Compare(large,largeShift,W,H,c.Token);}catch(OperationCanceledException){cancel=true;}}
try{BoundedRegistration.Compare([],[],4000,4000,token);}catch(ArgumentException){over=true;}
var flat=new byte[128*128*4];var ambiguous=BoundedRegistration.Compare(flat,flat,128,128,token);
bool tied=ambiguous.Objective==0&&ambiguous.RunnerUpObjective==0;
writer.WriteBoolean("pre_cancel",cancel);writer.WriteBoolean("over_budget_rejected",over);writer.WriteBoolean("ambiguous_flat_tie_observed",tied);
writer.WriteEndObject();await writer.FlushAsync(token);
if(failures!=0||!largePass||!cancel||!over||!tied)Environment.ExitCode=2;
static void WriteResult(Utf8JsonWriter w,BoundedRegistration.Result r,double ms)
{
    w.WriteNumber("shift_x",r.ShiftX);w.WriteNumber("shift_y",r.ShiftY);
    w.WriteNumber("objective",r.Objective);
    if(double.IsFinite(r.RunnerUpObjective))w.WriteNumber("runner_up_objective",r.RunnerUpObjective);
    else w.WriteNull("runner_up_objective");
    w.WriteBoolean("at_search_boundary",r.AtSearchBoundary);
    w.WriteNumber("coarse_stride",r.CoarseStride);w.WriteNumber("fine_stride",r.FineStride);
    w.WriteNumber("elapsed_ms",ms);
    WriteLocal(w,"unregistered",r.Unregistered);WriteLocal(w,"registered",r.Registered);
}
static void WriteLocal(Utf8JsonWriter w,string name,BoundedRegistration.Local a)
{
    w.WriteStartObject(name);w.WriteNumber("overlap",a.Overlap);w.WriteNumber("alpha_loss_left",a.AlphaLossLeft);
    w.WriteNumber("alpha_loss_right",a.AlphaLossRight);w.WriteNumber("mean",a.MeanWhiteRgb);
    w.WriteNumber("max",a.MaxWhiteRgb);w.WriteNumber("top4",a.TopFourMeanWhiteRgb);w.WriteEndObject();
}
