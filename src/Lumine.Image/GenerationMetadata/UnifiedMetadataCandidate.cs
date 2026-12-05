using System.Globalization;
using System.Text;

using Lumine.Core.GenerationMetadata;

namespace Lumine.Image.GenerationMetadata;

internal static class UnifiedMetadataCandidate
{
    internal const int ContractVersion=GenerationMetadataVersions.ContractVersion;
    internal const int ParserVersion=GenerationMetadataVersions.ParserVersion;
    private const int MaxProjectionValues=16_384;
    private const int MaxProjectionUtf8Bytes=16*1024*1024;

    internal static MetadataDocument Build(SourceStamp source,string container,IReadOnlyList<PngTextEntry> entries,
        IReadOnlyList<ExifRawField>? exif=null,IReadOnlyList<string>? extractionIssues=null,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(source);
        if(source.LibraryId<=0 || source.AssetId<=0 || source.Revision<=0 || source.Size<0)
            throw new ArgumentOutOfRangeException(nameof(source));
        ArgumentNullException.ThrowIfNull(entries);
        if(entries.Count>BoundedPngTextReader.MaxChunks ||
            (exif?.Count??0)>BoundedPngTextReader.MaxChunks ||
            (extractionIssues?.Count??0)>BoundedPngTextReader.MaxChunks)
            throw new InvalidDataException("Unified metadata entry count exceeded.");
        long rawTextBytes=0,rawExifBytes=0;
        foreach(var e in entries)
        {
            token.ThrowIfCancellationRequested();
            rawTextBytes+=(long)Encoding.UTF8.GetByteCount(e.Keyword)+Encoding.UTF8.GetByteCount(e.Text)
                +Encoding.UTF8.GetByteCount(e.Language)+Encoding.UTF8.GetByteCount(e.TranslatedKeyword);
            if(rawTextBytes>BoundedPngTextReader.MaxTotalText)
                throw new InvalidDataException("Unified raw text budget exceeded.");
        }
        foreach(var field in exif??[])
        {
            token.ThrowIfCancellationRequested();
            rawExifBytes+=field.Bytes.LongLength;
            if(rawExifBytes>BoundedPngTextReader.MaxEncodedTotal)
                throw new InvalidDataException("Unified raw EXIF budget exceeded.");
        }
        var raw=entries.ToArray();
        // Own selected EXIF bytes. No file handles, source paths or mutable caller buffers retained.
        var rawExif=(exif??[]).Select(f=>f with {Bytes=f.Bytes.ToArray()}).ToArray();
        var issues=new List<string>(extractionIssues??[]);
        var stages=new List<GenerationStage>();
        IReadOnlyList<GraphOutput> outputs=[];
        GraphResult? graph=null;
        FlatMetadata? flat=null;
        MetadataFamily family=MetadataFamily.Unknown;
        MetadataStatus status=MetadataStatus.Missing;
        bool hasGraph=raw.Any(e=>e.Keyword is "prompt" or "workflow");
        bool hasFlat=raw.Any(e=>e.Keyword=="parameters" || (e.Keyword=="Software" && e.Text=="NovelAI"));
        if(hasGraph && hasFlat)
        {
            family=MetadataFamily.Mixed;status=MetadataStatus.Ambiguous;
            issues.Add("Competing metadata families; no search projection selected.");
        }
        else if(hasGraph)
        {
            family=MetadataFamily.ComfyGraph;graph=ComfyGraphCandidate.Parse(raw,token);status=Status(graph.Status);
            issues.AddRange(graph.Issues); outputs=graph.Outputs;
            var prompt=raw.FirstOrDefault(e=>e.Keyword=="prompt");
            foreach(var s in graph.Stages)
            {
                token.ThrowIfCancellationRequested();
                MetadataProvenance P(string? node,string role)=>new(container,"prompt",prompt?.ChunkOffset??-1,node,role);
                // Even a single SaveImage output is a graph candidate, not execution evidence.
                bool linked=outputs.Any(o=>!o.Partial && o.StageIds.Contains(s.NodeId));
                var scope=!linked?ProjectionScope.Unassociated:
                    outputs.Count==1 && status==MetadataStatus.Recognized && issues.Count==0?ProjectionScope.OutputCandidate:ProjectionScope.StageCandidate;
                var prompts=s.Positive.Select(p=>new PromptValue("positive",p.Text,P(p.NodeId,"positive")))
                    .Concat(s.Negative.Select(p=>new PromptValue("negative",p.Text,P(p.NodeId,"negative")))).ToArray();
                var models=s.Models.Select(m=>new ModelValue(m.Name,m.Role,null,P(m.NodeId,m.Role))).ToArray();
                var loras=s.Loras.Select(l=>new LoraValue(l.Name,l.Role,l.Strength,[],P(l.NodeId,l.Role))).ToArray();
                stages.Add(new(s.NodeId,scope,Seed(s.Seed),s.Steps,s.Cfg,s.Sampler,s.Scheduler,null,null,
                    prompts,models,loras,s.Issues));
            }
        }
        else if(hasFlat)
        {
            flat=FlatMetadataCandidate.Parse(raw,token);status=Status(flat.Status);
            family=flat.Format=="novelai"?MetadataFamily.NovelAi:flat.Format=="mixed"?MetadataFamily.Mixed:MetadataFamily.A1111Compatible;
            issues.AddRange(flat.Issues);
            if(status is MetadataStatus.Recognized or MetadataStatus.Partial)
            {
                string key=family==MetadataFamily.NovelAi?"Comment":"parameters";
                var field=raw.FirstOrDefault(e=>e.Keyword==key);
                MetadataProvenance P(string role)=>new(container,key,field?.ChunkOffset??-1,null,role);
                var prompts=new List<PromptValue>();
                if(flat.Positive is not null)prompts.Add(new("positive",flat.Positive,P("positive")));
                if(flat.Negative is not null)prompts.Add(new("negative",flat.Negative,P("negative")));
                foreach(var c in flat.Characters)prompts.Add(new(c.Role,c.Text,P(c.Role),c.Index));
                IReadOnlyList<ModelValue> models=flat.Model is null?[]:
                    [new(flat.Model,family==MetadataFamily.NovelAi?"source-label":"declared-model",flat.ModelHash,
                        family==MetadataFamily.NovelAi?new(container,"Source",raw.FirstOrDefault(e=>e.Keyword=="Source")?.ChunkOffset??-1):P("model"))];
                var loras=flat.Loras.Select(l=>new LoraValue(l.Name,l.Origin,null,l.Arguments,P(l.Origin))).ToArray();
                stages.Add(new("declared",ProjectionScope.DeclaredFlat,Seed(flat.Seed),flat.Steps,flat.Cfg,flat.Sampler,
                    flat.Scheduler,flat.Width,flat.Height,prompts.AsReadOnly(),models,loras,flat.Issues));
            }
        }
        else if(raw.Length!=0 || rawExif.Length!=0 || issues.Count!=0)
            status=MetadataStatus.Unsupported;
        if(issues.Count!=0 && status==MetadataStatus.Recognized)status=MetadataStatus.Partial;
        // Bound fan-out from many stages referencing the same large literal before DB/search.
        long values=0,bytes=0;
        foreach(var s in stages)
        {
            token.ThrowIfCancellationRequested();
            values+=s.Prompts.Count+s.Models.Count+s.Loras.Count;
            foreach(var p in s.Prompts)bytes+=Encoding.UTF8.GetByteCount(p.Text);
            foreach(var m in s.Models)bytes+=Encoding.UTF8.GetByteCount(m.Name);
            foreach(var l in s.Loras)bytes+=Encoding.UTF8.GetByteCount(l.Name);
        }
        if(values>MaxProjectionValues || bytes>MaxProjectionUtf8Bytes)
        {
            issues.Add("Projection budget exceeded; raw retained, typed projection suppressed.");
            status=MetadataStatus.Partial;stages.Clear();outputs=[];graph=null;flat=null;
        }
        return new(ContractVersion,ParserVersion,source,container,family,status,raw,rawExif,
            stages.AsReadOnly(),outputs,issues.AsReadOnly(),graph,flat);
    }

    // Canonical decimal text: SQLite INTEGER is signed 64-bit. Never route uint64 seeds via double.
    internal static string? Seed(ulong? seed)=>seed?.ToString(CultureInfo.InvariantCulture);
    internal static bool TrySeed(string text,out ulong seed)=>
        ulong.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out seed) && Seed(seed)==text;
    private static MetadataStatus Status(string status)=>status switch
    {
        "recognized"=>MetadataStatus.Recognized,"partial"=>MetadataStatus.Partial,
        "ambiguous"=>MetadataStatus.Ambiguous,"invalid"=>MetadataStatus.Invalid,
        "missing"=>MetadataStatus.Missing,_=>MetadataStatus.Unsupported
    };
}
