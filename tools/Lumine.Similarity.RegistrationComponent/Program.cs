using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Lumine.Core;
using Lumine.Image;
using Lumine.Image.Similarity;

if(!OperatingSystem.IsWindows()||System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Windows NativeAOT required.");
if(args.Length!=5)throw new ArgumentException("doublefree, xcvg, reference, extras, output");
string[] roots=[Path.GetFullPath(args[0]),Path.GetFullPath(args[1])];
string reference=Path.GetFullPath(args[2]),extras=Path.GetFullPath(args[3]),output=Path.GetFullPath(args[4]);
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
using var extra=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(extras,"extras.json")));
JsonElement[] oracles=[oracle0.RootElement,oracle1.RootElement];
for(int i=0;i<2;i++)Require(Hash(Path.Combine(roots[i],"oracle.json"))==pins[i],"oracle pin mismatch");
using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(12));
var token=timeout.Token;
int failures=0,rows=0,parity=0;
int defaultRawAbsent=0,rawCaptured=0;
static FullResolutionSource Source(string path)
{
    var info=new FileInfo(path);
    using var guard=File.OpenRead(path);
    var identity=FileSourceIdentityProbe.ReadFast(guard);
    Require(identity is {IsFastIdentity:true},"fast source identity unavailable");
    return new(path,info.Length,info.LastWriteTimeUtc.Ticks,identity!.Value);
}
async Task<SimilarityRegistrationRaster?> Decode(string path,string hash,bool expectRaster=true)
{
    Require(Hash(path)==hash,"source byte mismatch");
    var source=Source(path);
    var legacy=await SimilarityImageExtractor.ExtractAndPublishAsync(source,
        (x,_)=>Task.FromResult(x),token,includeDetailedGrid:true,includePreview:true);
    var enabled=await SimilarityImageExtractor.ExtractAndPublishAsync(source,
        (x,_)=>Task.FromResult(x),token,includeDetailedGrid:true,includePreview:true,includeRegistrationRaster:true);
    Require(legacy.Status==SimilarityExtractionStatus.Ready&&enabled.Status==SimilarityExtractionStatus.Ready,
        "ordinary analysis must remain ready");
    Require(legacy.RegistrationRaster is null,"default raw raster allocated");
    defaultRawAbsent++;
    Require(legacy.Fingerprint==enabled.Fingerprint&&legacy.RasterSha256==enabled.RasterSha256&&
        legacy.Width==enabled.Width&&legacy.Height==enabled.Height,"default primary changed");
    var local=SimilarityVisualComparer.Compare(legacy,enabled);
    Require(local.NormalizedRasterDigestMatches&&local.Local.MaxWhiteRgb==0&&local.Local.MaxAlpha==0&&local.Local.MaxBlackRgb==0,
        "default detailed grid changed");
    Require(legacy.Preview is { } x&&enabled.Preview is { } y&&PreviewEqual(x,y),"default preview changed");
    Require(Hash(path)==hash,"source changed");
    Require((enabled.RegistrationRaster is not null)==expectRaster,"registration raster budget coverage differs");
    if(enabled.RegistrationRaster is { } raster)
    {
        Require(raster.Width==enabled.Width&&raster.Height==enabled.Height&&
            raster.ByteCount==checked(raster.Width*raster.Height*4),"captured raster shape");
        rawCaptured++;
    }
    parity++;
    return enabled.RegistrationRaster;
}
static bool PreviewEqual(SimilarityPreviewRaster x,SimilarityPreviewRaster y)
{
    if(x.Width!=y.Width||x.Height!=y.Height)return false;
    byte[] a=new byte[x.Width*4],b=new byte[x.Width*4];
    for(int i=0;i<x.Height;i++){x.CopyRowTo(i,a);y.CopyRowTo(i,b);if(!a.AsSpan().SequenceEqual(b))return false;}
    return true;
}
async Task<SimilarityRegistrationRaster> Fixture(int ds,string id)
{
    var p=oracles[ds].GetProperty("images").GetProperty(id);
    string rel=p.GetProperty("path").GetString()!;
    Require(rel=="calibration/"+id+".png"&&System.Text.RegularExpressions.Regex.IsMatch(id,"^[a-z0-9-]+$"),"unexpected fixture path");
    return (await Decode(Path.Combine(roots[ds],rel),p.GetProperty("sha256").GetString()!))!;
}
async Task<SimilarityRegistrationRaster?> Extra(string key,bool permitted=true)
{
    var row=extra.RootElement.GetProperty(key);string rel=row.GetProperty("file").GetString()!;
    Require(rel==key+".png"&&System.Text.RegularExpressions.Regex.IsMatch(key,"^[a-z0-9-]+$"),"unexpected control path");
    return await Decode(Path.Combine(extras,rel),row.GetProperty("sha256").GetString()!,permitted);
}
await using var file=new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None);
using var writer=new Utf8JsonWriter(file,new JsonWriterOptions{Indented=true});
writer.WriteStartObject();
writer.WriteBoolean("component_only",true);writer.WriteBoolean("rank_changed",false);
writer.WriteString("reference_sha256",ReferenceSha);
writer.WriteString("extras_manifest_sha256",Hash(Path.Combine(extras,"extras.json")));
writer.WriteStartArray("rows");
int dsIndex=0;
foreach(var data in expected.RootElement.EnumerateArray())
{
    string name=data.GetProperty("dataset").GetString()!;
    Require(name==(dsIndex==0?"doublefree":"xcvg")&&data.GetProperty("oracle_sha256").GetString()==pins[dsIndex],
        "reference dataset mismatch");
    string? cur=null;SimilarityRegistrationRaster? left=null;
    foreach(var row in data.GetProperty("rows").EnumerateArray())
    {
        token.ThrowIfCancellationRequested();
        string id=row.GetProperty("base").GetString()!,candidate=row.GetProperty("candidate").GetString()!;
        if(cur!=id){left=await Fixture(dsIndex,id);cur=id;}
        Require(left is not null,"missing base");
        SimilarityRegistrationRaster? right;
        if(candidate.EndsWith("-synthetic-shift8",StringComparison.Ordinal)||
            candidate.EndsWith("-synthetic-shift16",StringComparison.Ordinal)||
            candidate.EndsWith("-quantized",StringComparison.Ordinal))
            right=await Extra(name+"-"+candidate);
        else right=await Fixture(dsIndex,candidate);
        var t=Stopwatch.StartNew();
        var result=SimilarityRegistrationComparer.Compare(left!,right!,token);t.Stop();
        var xy=row.GetProperty("expected_shift");
        bool matches=result.ShiftX==xy[0].GetInt32()&&result.ShiftY==xy[1].GetInt32()&&
            Math.Abs(result.Registered.TopFourMeanWhiteRgb-row.GetProperty("expected_top4").GetDouble())<.01&&
            Math.Abs(result.Registered.Overlap-row.GetProperty("expected_overlap").GetDouble())<1e-8;
        if(!matches)failures++;
        rows++;
        writer.WriteStartObject();writer.WriteString("dataset",name);writer.WriteString("base",id);writer.WriteString("candidate",candidate);
        writer.WriteString("label",row.GetProperty("label").GetString());writer.WriteBoolean("matches_reference",matches);
        WriteResult(writer,result,t.Elapsed.TotalMilliseconds);writer.WriteEndObject();
    }
    dsIndex++;
}
writer.WriteEndArray();
writer.WriteNumber("rows_count",rows);writer.WriteNumber("reference_failures",failures);
Require(rows==89,"row count differs");
writer.WriteStartObject("large_actual_png_pair");
var loadClock=Stopwatch.StartNew();
var large=await Extra("large");var shifted=await Extra("large-shift8");loadClock.Stop();
Require(large is not null&&shifted is not null,"large raw missing");
long alloc=GC.GetAllocatedBytesForCurrentThread();
var watch=Stopwatch.StartNew();var big=SimilarityRegistrationComparer.Compare(large!,shifted!,token);watch.Stop();
long allocated=GC.GetAllocatedBytesForCurrentThread()-alloc;
bool largePass=big.ShiftX==-8&&big.ShiftY==0&&big.Registered.TopFourMeanWhiteRgb==0;
writer.WriteBoolean("pass",largePass);writer.WriteNumber("bytes_per_raster",large!.ByteCount);
writer.WriteNumber("encoded_bytes",extra.RootElement.GetProperty("large").GetProperty("bytes").GetInt64());
writer.WriteNumber("legacy_and_optional_both_inputs_ms",loadClock.Elapsed.TotalMilliseconds);
writer.WriteNumber("allocated_working_bytes",allocated);writer.WriteNumber("process_peak_working_set",Process.GetCurrentProcess().PeakWorkingSet64);
WriteResult(writer,big,watch.Elapsed.TotalMilliseconds);writer.WriteEndObject();
var over=await Extra("over-budget",false);var flat=await Extra("flat");
var flatResult=SimilarityRegistrationComparer.Compare(flat!,flat!,token);
bool tied=flatResult.ExactObjectiveTie;
bool transparentLoss=flatResult.Registered.AlphaLossLeft==0&&flatResult.Registered.AlphaLossRight==0&&flatResult.Unregistered.AlphaLossLeft==0&&flatResult.Unregistered.AlphaLossRight==0;
bool shape=false,cancel=false,callback=false,extractCancel=false;
try{SimilarityRegistrationComparer.Compare(large!,flat!,token);}catch(ArgumentException){shape=true;}
using(var c=new CancellationTokenSource())
{
    c.Cancel();
    try{SimilarityRegistrationComparer.Compare(large!,shifted!,c.Token);}catch(OperationCanceledException){cancel=true;}
    try
    {
        await SimilarityImageExtractor.ExtractAndPublishAsync(Source(Path.Combine(extras,"flat.png")),
            (x,_)=>{callback=true;return Task.FromResult(x);},c.Token,includeRegistrationRaster:true);
    }
    catch(OperationCanceledException){extractCancel=true;}
}
writer.WriteBoolean("pre_cancel",cancel);writer.WriteBoolean("extract_pre_cancel_no_callback",extractCancel&&!callback);
writer.WriteBoolean("over_budget_optional_null",over is null);writer.WriteBoolean("different_canvas_rejected",shape);
writer.WriteBoolean("ambiguous_flat_tie_observed",tied);
writer.WriteBoolean("transparent_no_omitted_opacity",transparentLoss);
writer.WriteNumber("default_raw_absent",defaultRawAbsent);writer.WriteNumber("raw_captured",rawCaptured);
writer.WriteNumber("ordinary_parity",parity);writer.WriteEndObject();await writer.FlushAsync(token);
if(failures!=0||!largePass||!cancel||!extractCancel||callback||over is not null||!shape||!tied||!transparentLoss)Environment.ExitCode=2;
static void WriteResult(Utf8JsonWriter w,SimilarityRegistrationEvidence r,double ms)
{
    w.WriteNumber("shift_x",r.ShiftX);w.WriteNumber("shift_y",r.ShiftY);
    w.WriteNumber("objective",r.Objective);
    if(r.RunnerUpObjective is {} second)w.WriteNumber("runner_up_objective",second);else w.WriteNull("runner_up_objective");
    w.WriteBoolean("at_search_boundary",r.AtSearchBoundary);w.WriteBoolean("exact_objective_tie",r.ExactObjectiveTie);
    w.WriteNumber("coarse_stride",r.CoarseStride);w.WriteNumber("fine_stride",r.FineStride);
    w.WriteNumber("elapsed_ms",ms);WriteLocal(w,"unregistered",r.Unregistered);WriteLocal(w,"registered",r.Registered);
}
static void WriteLocal(Utf8JsonWriter w,string name,SimilarityRegistrationLocal a)
{
    w.WriteStartObject(name);w.WriteNumber("overlap",a.Overlap);w.WriteNumber("alpha_loss_left",a.AlphaLossLeft);
    w.WriteNumber("alpha_loss_right",a.AlphaLossRight);w.WriteNumber("mean",a.MeanWhiteRgb);
    w.WriteNumber("max",a.MaxWhiteRgb);w.WriteNumber("top4",a.TopFourMeanWhiteRgb);w.WriteEndObject();
}
