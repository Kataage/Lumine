using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using Lumine.Core;
using Lumine.Core.Similarity;
using Lumine.Image;
using Lumine.Image.Similarity;

// Diagnostic-only separate black-composite hypothesis. Existing product
// descriptors and ranking functions are not edited. No inferred identity,
// database, file mutation, user libraries, or automatic promotion.
const string OraclePin="dbcb0b362f399a6ed1766dec53bd15a92da16952c46b77ca240367f36d8b9b79";
const string AlternativePin="a9e55dab5b6e5631dcc81a1e2538f6021094a71db6ea86b663c1df6eb84207b8";
const string ReferencePin="d26d0841beca6bf380517d5a0dd64442365bb80f9860171a78a547ee70055b23";
if(!OperatingSystem.IsWindows()||System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported)
    throw new InvalidOperationException("Windows NativeAOT required");
if(args.Length!=5)throw new ArgumentException("fixture alternatives reference large output");
var fixture=Path.GetFullPath(args[0]);var alternatives=Path.GetFullPath(args[1]);
var reference=Path.GetFullPath(args[2]);var large=Path.GetFullPath(args[3]);var output=Path.GetFullPath(args[4]);
static string Hash(string p)=>Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(p)));
static void Require(bool ok,string message){if(!ok)throw new InvalidDataException(message);}
Require(Hash(Path.Combine(fixture,"oracle.json"))==OraclePin,"oracle pin mismatch");
Require(Hash(Path.Combine(alternatives,"alternatives.json"))==AlternativePin,"alternative pin mismatch");
Require(Hash(reference)==ReferencePin,"reference pin mismatch");
VipsRuntimePolicy.EnsureConfigured(CoreResourcePolicy.Default);
Require(VipsRuntimePolicy.IsProcessLifetimePinned,"Windows native decoder not pinned");
using var oracle=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(fixture,"oracle.json")));
using var alt=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(alternatives,"alternatives.json")));
using var prior=JsonDocument.Parse(File.ReadAllBytes(reference));
var entries=oracle.RootElement.GetProperty("images").EnumerateObject().OrderBy(x=>x.Name,StringComparer.Ordinal).ToArray();
var altEntries=alt.RootElement.GetProperty("alternatives");
Require(entries.Length==85&&altEntries.EnumerateObject().Count()==71,"invalid roster");
var policy=new SimilarityQueryPolicy(8,8,24,64);var geoPolicy=new SimilarityGeometryQueryPolicy(8,24,64);
var ids=new Dictionary<string,long>(StringComparer.Ordinal);var reverse=new Dictionary<long,string>();
var white=new List<SimilarityCandidateRow>();var black=new List<SimilarityCandidateRow>();
var source=new Dictionary<string,SimilarityExtractionResult>(StringComparer.Ordinal);
var paths=new List<(string Path,string Hash)>();
double lastExtractionMs=0;
int whiteParity=0,blackParity=0,opaqueNull=0;
async Task<SimilarityExtractionResult> Extract(string path,string hash,bool detail,bool includeBlack=false)
{
    Require(Hash(path)==hash,"file digest mismatch");
    paths.Add((path,hash));var file=new FileInfo(path);
    FileSourceIdentity? identity;
    using(var stream=File.OpenRead(path))identity=FileSourceIdentityProbe.ReadFast(stream);
    Require(identity is {IsFastIdentity:true},"fast Windows source identity is required");
    var t=Stopwatch.StartNew();
    var r=await SimilarityImageExtractor.ExtractAndPublishAsync(new FullResolutionSource(path,file.Length,file.LastWriteTimeUtc.Ticks,identity!.Value),
        (x,_)=>Task.FromResult(x),includeDetailedGrid:detail,includeBlackBackgroundFingerprint:includeBlack);
    t.Stop();lastExtractionMs=t.Elapsed.TotalMilliseconds;
    Require(r.Status==SimilarityExtractionStatus.Ready&&r.Fingerprint is {IsCanonical:true},"extraction failed");
    return r;
}
var timer=Stopwatch.StartNew();
foreach(var e in entries)
{
    var id=white.Count+1L;ids.Add(e.Name,id);reverse.Add(id,e.Name);
    string rel=e.Value.GetProperty("path").GetString()!;
    Require(rel=="calibration/"+e.Name+".png","unexpected source path");
    var path=Path.Combine(fixture,rel);var sourceHash=e.Value.GetProperty("sha256").GetString()!;
    var legacy=await Extract(path,sourceHash,true);
    var r=await Extract(path,sourceHash,true,true);
    var comparison=SimilarityVisualComparer.Compare(legacy,r);
    Require(legacy.BlackBackgroundFingerprint is null&&legacy.Fingerprint==r.Fingerprint&&
        comparison.NormalizedRasterDigestMatches&&comparison.Local.MaxWhiteRgb==0&&
        comparison.Local.MaxAlpha==0&&comparison.Local.MaxBlackRgb==0,"primary extraction/grid changed");
    whiteParity++;
    source.Add(e.Name,r);white.Add(new(id,1,r.Fingerprint!.Value));
    if(altEntries.TryGetProperty(e.Name,out var a))
    {
        var p=Path.Combine(alternatives,e.Name+".png");
        Require(new FileInfo(p).Length==a.GetProperty("length").GetInt64(),"alternate length mismatch");
        var b=await Extract(p,a.GetProperty("sha256").GetString()!,false,true);
        Require(b.BlackBackgroundFingerprint is null&&r.BlackBackgroundFingerprint==b.Fingerprint,
            "one-pass descriptor differs from opaque black export");
        blackParity++;
        black.Add(new(id,1,r.BlackBackgroundFingerprint!.Value));
    }
    else
    {
        Require(r.BlackBackgroundFingerprint is null,"opaque source has alternate");
        opaqueNull++;
    }
}
timer.Stop();
var extractionMs=timer.Elapsed.TotalMilliseconds;
Require(whiteParity==85&&blackParity==71&&opaqueNull==14,"one-pass parity coverage incomplete");
// Large synthetic alpha and opaque control. Comparison measures the extraction
// only, after fixture SHA and source identity. OS caches are not flushed.
const string LargePin="4276eea69d762f36ce5e7aa6bc8c6a2d4f87ee515b54a1cad477521ff870961d";
Require(Hash(Path.Combine(large,"large.json"))==LargePin,"large fixture pin mismatch");
using var largeManifest=JsonDocument.Parse(File.ReadAllBytes(Path.Combine(large,"large.json")));
string AlphaHash=largeManifest.RootElement.GetProperty("alpha").GetProperty("sha256").GetString()!;
string BlackHash=largeManifest.RootElement.GetProperty("black").GetProperty("sha256").GetString()!;
string alphaPath=Path.Combine(large,"alpha.png"),blackPath=Path.Combine(large,"black.png");
var largeBlack=await Extract(blackPath,BlackHash,false,true);
Require(largeBlack.BlackBackgroundFingerprint is null,"large opaque source has alternate");
var largeTimings=new List<(bool Enabled,double Milliseconds)>();
SimilarityExtractionResult? largeLegacy=null;
foreach(bool enabled in new[]{false,true,true,false,false,true,true,false})
{
    var r=await Extract(alphaPath,AlphaHash,true,enabled);
    largeTimings.Add((enabled,lastExtractionMs));
    largeLegacy??=r;
    var same=SimilarityVisualComparer.Compare(largeLegacy,r);
    Require(same.NormalizedRasterDigestMatches&&same.Local.MaxWhiteRgb==0&&same.Local.MaxAlpha==0&&
        same.Local.MaxBlackRgb==0&&largeLegacy.Fingerprint==r.Fingerprint,"large primary differs");
    Require(enabled?r.BlackBackgroundFingerprint==largeBlack.Fingerprint:r.BlackBackgroundFingerprint is null,
        "large alternate differs from opaque export");
}
// Cancellation before the explicit extraction may not publish a result.
var cancelIdentity=FileSourceIdentityProbe.Read(alphaPath);
Require(cancelIdentity.IsFastIdentity,"large fixture requires fast identity");
var stat=new FileInfo(alphaPath);using var cts=new CancellationTokenSource();cts.Cancel();
bool published=false,cancelObserved=false;
try
{
    _=await SimilarityImageExtractor.ExtractAndPublishAsync(new FullResolutionSource(alphaPath,stat.Length,
        stat.LastWriteTimeUtc.Ticks,cancelIdentity.Value),(value,_)=>{published=true;return Task.FromResult(value);},
        cts.Token,includeBlackBackgroundFingerprint:true);
}
catch(OperationCanceledException){cancelObserved=true;}
Require(cancelObserved&&!published,"cancelled alternate published");
var whiteRows=white.ToArray();var blackRows=black.ToArray();
var blackById=black.ToDictionary(x=>x.AssetId);
var opaqueRows=white.Where(x=>!blackById.ContainsKey(x.AssetId)).ToArray();
Require(blackRows.Length==71&&opaqueRows.Length==14,"alpha roster differs");
var queries=prior.RootElement.GetProperty("queries").EnumerateObject().Select(x=>x.Name).ToArray();
Require(queries.Length==7,"reference query roster");
string[] Near(long id,SimilarityFingerprint fp,SimilarityCandidateRow[] rows)=>
    SimilarityCandidateSearch.Search(rows,id,fp,policy).Candidates.Select(x=>reverse[x.AssetId]).ToArray();
string[] Geo(string name)=>
    SimilarityGeometrySearch.Search(whiteRows,ids[name],SimilarityGeometryComparer.BuildQueryVariants(source[name]).ToArray(),geoPolicy)
        .Candidates.Select(x=>reverse[x.AssetId]).ToArray();
string[] Strings(JsonElement e)=>e.EnumerateArray().Select(v=>v.GetString()!).ToArray();
var results=new Dictionary<string,(string[] Near,string[] Geometry,string[] Extra,string[] ReverseExtra)>();
foreach(var name in queries)
{
    var id=ids[name];var fp=source[name].Fingerprint!.Value;
    var baseline=Near(id,fp,whiteRows);var geometry=Geo(name);
    var p=prior.RootElement.GetProperty("queries").GetProperty(name);
    Require(baseline.SequenceEqual(Strings(p.GetProperty("near")))&&geometry.SequenceEqual(Strings(p.GetProperty("geometry"))),"production baseline list differs");
    // A distinct optional shelf, not a mixed rank. Existing near and geometry
    // lists remain unchanged. Compare only opposite alpha classes.
    var extra=Near(id,blackById[id].Fingerprint,opaqueRows).Except(baseline,StringComparer.Ordinal).ToArray();
    var export=name+"-black";var exportId=ids[export];var eb=Near(exportId,source[export].Fingerprint!.Value,whiteRows);
    var reverseExtra=Near(exportId,source[export].Fingerprint!.Value,blackRows).Except(eb,StringComparer.Ordinal).ToArray();
    Require(extra.Contains(export,StringComparer.Ordinal)&&reverseExtra.Contains(name,StringComparer.Ordinal),"expected background counterpart missing");
    results.Add(name,(baseline,geometry,extra,reverseExtra));
}
// Bounded synthetic scan of a secondary 50%-transparent catalog; no database
// storage or product latency claim. Independent exact oracle for every row.
var scale=new List<(int Rows,int AltRows,long Matches,double BaselineMs,double ExtraMs,long BaseCount,long ExtraCount)>();
ulong Key(ulong x){x+=0x9e3779b97f4a7c15UL;x=(x^(x>>30))*0xbf58476d1ce4e5b9UL;x=(x^(x>>27))*0x94d049bb133111ebUL;return x^(x>>31);}
SimilarityFingerprint F(long i)=>i%101==0?new(0,(ulong)(i%16),0,0,0,0):new(Key((ulong)i),Key((ulong)i+1)&0x7fffffffffffffffUL,Key((ulong)i+2),Key((ulong)i+3),Key((ulong)i+4),Key((ulong)i+5)&0x7fffffffffffffffUL);
var zero=new SimilarityFingerprint();
IEnumerable<(int Rank,int P255,int P63,int D64,long Id)> Oracle(SimilarityCandidateRow[] rows)
{
    foreach(var x in rows)
    {
        var a=x.Fingerprint;
        int d=BitOperations.PopCount(a.D64),p=BitOperations.PopCount(a.P63),s=BitOperations.PopCount(a.P255A)+BitOperations.PopCount(a.P255B)+BitOperations.PopCount(a.P255C)+BitOperations.PopCount(a.P255D);
        int val=Math.Min(d<=8?d*63*255:int.MaxValue,Math.Min(p<=8?p*64*255:int.MaxValue,s<=24?s*64*63:int.MaxValue));
        if(val!=int.MaxValue)yield return (val,s,p,d,x.AssetId);
    }
}
foreach(int n in new[]{4000,10000,100000,400000})
{
    var all=Enumerable.Range(1,n).Select(i=>new SimilarityCandidateRow(i+1,1,F(i))).ToArray();
    var subset=all.Where(r=>r.AssetId%2==0).ToArray();
    var oa=Oracle(all).Order().ToArray();var ob=Oracle(subset).Order().ToArray();
    for(int repetition=0;repetition<3;repetition++)
    {
        timer.Restart();var a=SimilarityCandidateSearch.Search(all,1,zero,policy);timer.Stop();double ms=timer.Elapsed.TotalMilliseconds;
        timer.Restart();var b=SimilarityCandidateSearch.Search(subset,1,zero,policy);timer.Stop();double extraMs=timer.Elapsed.TotalMilliseconds;
        Require(a.MatchCount==oa.Length&&a.Candidates.Select(x=>x.AssetId).SequenceEqual(oa.Take(64).Select(x=>x.Id)),"synthetic baseline rank mismatch");
        Require(b.MatchCount==ob.Length&&b.Candidates.Select(x=>x.AssetId).SequenceEqual(ob.Take(64).Select(x=>x.Id)),"synthetic supplement rank mismatch");
        scale.Add((n,subset.Length,b.MatchCount,ms,extraMs,a.MatchCount,b.MatchCount));
    }
}
foreach(var p in paths)Require(Hash(p.Path)==p.Hash,"source bytes changed");
using var f=new FileStream(output,FileMode.CreateNew,FileAccess.Write);using var writer=new Utf8JsonWriter(f,new JsonWriterOptions{Indented=true});
writer.WriteStartObject();writer.WriteString("oracle_sha256",OraclePin);writer.WriteString("alternative_sha256",AlternativePin);
writer.WriteString("reference_sha256",ReferencePin);writer.WriteBoolean("product_storage_measured",false);writer.WriteBoolean("release_qualified",false);
writer.WriteNumber("white_rows",whiteRows.Length);writer.WriteNumber("transparent_alternatives",blackRows.Length);
writer.WriteNumber("opaque_rows",opaqueRows.Length);writer.WriteNumber("extraction_ms_including_reference_reads",extractionMs);
writer.WriteNumber("white_primary_parity",whiteParity);writer.WriteNumber("black_export_parity",blackParity);
writer.WriteNumber("opaque_null",opaqueNull);writer.WriteBoolean("cancel_before_publish",cancelObserved&&!published);
writer.WriteString("large_manifest_sha256",LargePin);
writer.WriteStartArray("large_alpha_trials");
foreach(var trial in largeTimings)
{writer.WriteStartObject();writer.WriteBoolean("enabled",trial.Enabled);writer.WriteNumber("extract_ms",trial.Milliseconds);writer.WriteEndObject();}
writer.WriteEndArray();
writer.WriteStartObject("queries");
foreach(var (name,r) in results)
{
    writer.WriteStartObject(name);
    void Array(string key,string[] a){writer.WriteStartArray(key);foreach(var item in a)writer.WriteStringValue(item);writer.WriteEndArray();}
    Array("near",r.Near);Array("geometry",r.Geometry);Array("supplement",r.Extra);Array("reverse_supplement",r.ReverseExtra);
    writer.WriteEndObject();
}
writer.WriteEndObject();
writer.WriteStartArray("scale");
foreach(var r in scale)
{
    writer.WriteStartObject();writer.WriteNumber("rows",r.Rows);writer.WriteNumber("alternate_rows",r.AltRows);
    writer.WriteNumber("baseline_ms",r.BaselineMs);writer.WriteNumber("supplement_ms",r.ExtraMs);
    writer.WriteNumber("baseline_count",r.BaseCount);writer.WriteNumber("supplement_count",r.ExtraCount);writer.WriteEndObject();
}
writer.WriteEndArray();writer.WriteEndObject();writer.Flush();
Console.WriteLine("ONEPASS BLACK: 85 primary, 71 alternate, 14 opaque parity, 8 large alpha trials, cancellation, 14 ranks exact and 7+7 counterparts; diagnostic only");
