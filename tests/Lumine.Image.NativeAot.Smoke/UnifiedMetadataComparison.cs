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
        Console.WriteLine("[metadata-818-unified] candidate contract assertions passed");
    }
}
