namespace Lumine.Image.MetadataExperiment;

internal static class UnifiedMetadataComparison
{
    private static PngTextEntry E(string k,string v)=>new(k,v,"iTXt",123,false,"","");
    private static void Require(bool ok,string name)
    {if(!ok)throw new InvalidOperationException("Unified metadata #818: "+name);}
    internal static void Run()
    {
        var stamp=new SourceStamp(1,2,3,200,638000000000000000,"identity");
        var text=E("parameters","日本語\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 18446744073709551615, Size: 512x768");
        var d=UnifiedMetadataCandidate.Build(stamp,"png",[text]);
        Require(d.Status==MetadataStatus.Recognized && d.Family==MetadataFamily.A1111Compatible &&
            d.Stages.Single().Scope==ProjectionScope.DeclaredFlat,"flat projection");
        Require(d.Stages.Single().SeedDecimal=="18446744073709551615" &&
            UnifiedMetadataCandidate.TrySeed(d.Stages.Single().SeedDecimal!,out var seed) && seed==ulong.MaxValue,"uint64 exact");
        Require(!UnifiedMetadataCandidate.TrySeed("18446744073709551616",out _) &&
            !UnifiedMetadataCandidate.TrySeed("01",out _) && !UnifiedMetadataCandidate.TrySeed("-1",out _) &&
            UnifiedMetadataCandidate.TrySeed("0",out _),"canonical seeds");
        Require(d.Stages.Single().Prompts.Single(p=>p.Role=="negative").Origin.Offset==123,"provenance");
        Require(d.IsCurrent(stamp,UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp with {Revision=4},UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp with {Identity="changed"},UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp with {ModifiedUtcTicks=stamp.ModifiedUtcTicks+1},UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp with {Size=201},UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp with {LibraryId=3},UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp with {AssetId=9},UnifiedMetadataCandidate.ParserVersion) &&
            !d.IsCurrent(stamp,UnifiedMetadataCandidate.ParserVersion+1),"stale guards");
        var mixed=UnifiedMetadataCandidate.Build(stamp,"png",[text,E("prompt","{}")]);
        Require(mixed.Status==MetadataStatus.Ambiguous && mixed.Stages.Count==0 && mixed.RawText.Count==2,"mixed raw only");
        var dup=UnifiedMetadataCandidate.Build(stamp,"png",[text,text]);
        Require(dup.Status==MetadataStatus.Ambiguous && dup.Stages.Count==0 && dup.RawText.Count==2,"duplicates");
        Require(UnifiedMetadataCandidate.Build(stamp,"png",[]).Status==MetadataStatus.Missing,"missing");
        Require(UnifiedMetadataCandidate.Build(stamp,"png",[E("Comment","ordinary")]).Status==MetadataStatus.Unsupported,"ordinary metadata");
        var exif=new ExifRawField(0x9286,7,"ExifIFD",10,[1,2,3]);
        var raw=UnifiedMetadataCandidate.Build(stamp,"jpeg",[],[exif],["unsupported encoding"]);
        exif.Bytes[0]=99;
        Require(raw.Status==MetadataStatus.Unsupported && raw.RawExif.Single().Bytes[0]==1,"raw ownership");
        Require(UnifiedMetadataCandidate.Build(stamp,"jpeg",[text],null,["unparsed field"]).Status==MetadataStatus.Partial,"extraction issue");
        var malformed=UnifiedMetadataCandidate.Build(stamp,"png",[E("prompt","{")]);
        Require(malformed.Status==MetadataStatus.Invalid && malformed.Stages.Count==0 && malformed.RawText.Single().Text=="{","invalid raw");
        var graph=UnifiedMetadataCandidate.Build(stamp,"png",[E("workflow","{}")]);
        Require(graph.Status==MetadataStatus.Missing && graph.Family==MetadataFamily.ComfyGraph && graph.Stages.Count==0,"UI graph only");
        // Use the independently authored standard graph fixture from the existing graph test.
        const string api = """
            {"ck":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"base.safetensors"}},
             "p":{"class_type":"CLIPTextEncode","inputs":{"text":"portrait","clip":["ck",1]}},
             "n":{"class_type":"CLIPTextEncode","inputs":{"text":"blur","clip":["ck",1]}},
             "l":{"class_type":"EmptyLatentImage","inputs":{"width":512,"height":512}},
             "s":{"class_type":"KSampler","inputs":{"model":["ck",0],"positive":["p",0],"negative":["n",0],"latent_image":["l",0],"seed":42,"steps":25,"cfg":7,"sampler_name":"euler","scheduler":"normal","denoise":1}},
             "d":{"class_type":"VAEDecode","inputs":{"samples":["s",0],"vae":["ck",2]}},
             "save":{"class_type":"SaveImage","inputs":{"images":["d",0]}}}
            """;
        var complete=UnifiedMetadataCandidate.Build(stamp,"png",[E("prompt",api)]);
        Require(complete.Status==MetadataStatus.Recognized &&
            complete.Stages.Single().Scope==ProjectionScope.OutputCandidate &&
            complete.Stages.Single().Prompts.Single(v=>v.Role=="positive").Origin.NodeId=="p","connected candidate");
        var partial=UnifiedMetadataCandidate.Build(stamp,"webp",[E("prompt",api)],null,["unparsed field"]);
        Require(partial.Status==MetadataStatus.Partial &&
            partial.Stages.Single().Scope==ProjectionScope.StageCandidate,"incomplete extraction cannot promote output");
        var noSave=api.Replace("\"class_type\":\"SaveImage\"","\"class_type\":\"UnknownSave\"",StringComparison.Ordinal);
        var disconnected=UnifiedMetadataCandidate.Build(stamp,"png",[E("prompt",noSave)]);
        Require(disconnected.Status==MetadataStatus.Partial &&
            disconnected.Stages.Single().Scope==ProjectionScope.Unassociated,"unassociated sampler");
        var multi=api.TrimEnd()[..^1]+",\"save2\":{\"class_type\":\"SaveImage\",\"inputs\":{\"images\":[\"d\",0]}}}";
        Require(UnifiedMetadataCandidate.Build(stamp,"png",[E("prompt",multi)]).Stages.Single().Scope==ProjectionScope.StageCandidate,"multiple output ambiguity");
        try
        {
            _=UnifiedMetadataCandidate.Build(stamp,"png",[E("Comment",new string('x',BoundedPngTextReader.MaxTotalText))]);
            throw new InvalidOperationException("Raw text limit ignored.");
        }
        catch(InvalidDataException){}
        Console.WriteLine("[metadata-818-unified] candidate contract assertions passed");
    }
}
