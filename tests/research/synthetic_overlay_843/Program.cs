using System.Security.Cryptography;
using System.Text.Json;
using Lumine.Core;
using Lumine.Core.Similarity;
using Lumine.Image;
using Lumine.Image.Similarity;

const string OraclePin = "8132e613a4eb221741adc57a6dc40944a9ef10bcfcfec23825137367a6b88add";
static void Require(bool ok, string reason)
{
    if (!ok) throw new InvalidDataException(reason);
}
static string Digest(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

Require(args.Length == 2 && OperatingSystem.IsWindows(), "Use Windows with synthetic fixture directory and fresh JSON output");
var root = Path.GetFullPath(args[0]);
var oracle = Path.Combine(root, "synthetic-oracle.json");
Require(Digest(oracle) == OraclePin, "Wrong diagnostic oracle");
using var manifest = JsonDocument.Parse(File.ReadAllBytes(oracle));
var m = manifest.RootElement;
Require(m.GetProperty("version").GetString() == "843-overlay-synthetic-v1", "Wrong isolated fixture");
var files = m.GetProperty("files").EnumerateObject()
    .OrderBy(e=>Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("843-opaque-order-v1:" + e.Name))),StringComparer.Ordinal).ToArray();
Require(files.Length == 32, "Unexpected input count");
var opaque = Path.Combine(root,"opaque-input");
Require(!Directory.Exists(opaque) && !File.Exists(opaque), "Opaque input directory must be new");
Directory.CreateDirectory(opaque);
var names = new Dictionary<string,long>(StringComparer.Ordinal);
var sources = new Dictionary<long, FullResolutionSource>();
var details = new Dictionary<long, SimilarityExtractionResult>();
var rows = new List<SimilarityCandidateRow>();
foreach(var f in files)
{
    var id = rows.Count + 1L;
    Require(f.Name == Path.GetFileName(f.Name) && f.Name.EndsWith(".png",StringComparison.Ordinal), "Unexpected file name");
    var original = Path.Combine(root,"images",f.Name);
    Require(Digest(original) == f.Value.GetString(), "Fixture differs");
    var path = Path.Combine(opaque, FormattableString.Invariant($"{id:D2}.png"));
    File.Copy(original,path);
    Require(Digest(path) == f.Value.GetString(),"Opaque input differs");
    var info = new FileInfo(path);
    var source = new FullResolutionSource(path, info.Length, info.LastWriteTimeUtc.Ticks, FileSourceIdentityProbe.Read(path).Value);
    var d = await SimilarityImageExtractor.ExtractAndPublishAsync(source,(result,_)=>Task.FromResult(result),includeDetailedGrid:true);
    Require(d.Status == SimilarityExtractionStatus.Ready && d.Width == 192 && d.Height == 192 && d.Fingerprint.HasValue, "Unexpected extraction");
    names.Add(f.Name,id);
    sources.Add(id,source);
    details.Add(id,d);
    rows.Add(new(id,1,d.Fingerprint!.Value));
}
var pairs = m.GetProperty("pairs").EnumerateArray().ToArray();
Require(pairs.Length == 28, "Unexpected isolated contrast count");
var policy = new SimilarityQueryPolicy(8,8,24,64);
var catalog = rows.ToArray();
using var fs = new FileStream(args[1],FileMode.CreateNew,FileAccess.Write,FileShare.None);
using var writer = new Utf8JsonWriter(fs,new JsonWriterOptions{Indented=true});
writer.WriteStartObject();
writer.WriteString("fixture","843-overlay-synthetic-v1");
writer.WriteBoolean("qualification",false);
writer.WriteString("oracle_sha256",OraclePin);
writer.WriteNumber("extracted",details.Count);
writer.WriteNumber("near_d64",8); writer.WriteNumber("near_p63",8); writer.WriteNumber("near_p255",24); writer.WriteNumber("limit",64);
writer.WriteStartArray("pairs");
foreach(var p in pairs)
{
    long a=names[p.GetProperty("query").GetString()!], b=names[p.GetProperty("candidate").GetString()!];
    string label=p.GetProperty("label").GetString()!;
    Require(label is "byte_exact" or "overlay_derivative" or "meaningful_local_edit", "Unexpected isolated label");
    var exact=await SimilarityByteVerifier.CompareAndObserveAsync(sources[a],sources[b],SimilarityByteVerifier.MaxCombinedBytes,(v,_)=>Task.FromResult(v));
    Require(exact.Identical == (label=="byte_exact"),"Unexpected exact duplicate result");
    var evidence=SimilarityVisualComparer.Compare(details[a],details[b]);
    var candidates=SimilarityCandidateSearch.Search(catalog,a,details[a].Fingerprint!.Value,policy);
    int rank=0;
    for(int i=0;i<candidates.Candidates.Count;i++)
        if(candidates.Candidates[i].AssetId == b){rank=i+1;break;}
    writer.WriteStartObject();
    writer.WriteNumber("query_id",a);writer.WriteNumber("candidate_id",b);
    writer.WriteString("label",label);
    writer.WriteBoolean("byte_identical",exact.Identical);
    writer.WriteBoolean("normalized_raster_matches",evidence.NormalizedRasterDigestMatches);
    if(rank>0)writer.WriteNumber("near_rank",rank);else writer.WriteNull("near_rank");
    writer.WriteNumber("near_match_count",candidates.MatchCount);
    writer.WriteNumber("d64",evidence.Distances.D64);writer.WriteNumber("p63",evidence.Distances.P63);writer.WriteNumber("p255",evidence.Distances.P255);
    writer.WriteNumber("local_mean",evidence.Local.MeanWhiteRgb);writer.WriteNumber("local_max",evidence.Local.MaxWhiteRgb);writer.WriteNumber("local_top4",evidence.Local.TopFourMeanWhiteRgb);
    writer.WriteNumber("changed_pixels",p.GetProperty("changed_pixels").GetInt32());
    if(p.TryGetProperty("abs_delta_per_channel",out var delta))writer.WriteNumber("abs_delta",delta.GetInt32());
    // Distinguish polarity without using file names as a scoring signal.
    if(label=="overlay_derivative")writer.WriteString("overlay_polarity",p.GetProperty("candidate").GetString()!.Contains("-dark-",StringComparison.Ordinal)?"dark":"light");
    writer.WriteEndObject();
}
writer.WriteEndArray();
foreach(var f in files)
    Require(Digest(Path.Combine(root,"images",f.Name))==f.Value.GetString() &&
        Digest(sources[names[f.Name]].SourcePath)==f.Value.GetString(),"Input modified");
writer.WriteBoolean("fixture_integrity",true);
writer.WriteEndObject(); writer.Flush();
