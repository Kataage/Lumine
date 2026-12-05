namespace Lumine.Image.MetadataExperiment;

internal static class FlatMetadataComparison
{
    private static PngTextEntry E(string key,string text) => new(key,text,"iTXt",0,false,"","");
    private static FlatMetadata A(string text) => FlatMetadataCandidate.Parse([E("parameters",text)]);
    private static FlatMetadata N(string json, string? description=null)
    {
        var entries = new List<PngTextEntry>{E("Software","NovelAI"),E("Comment",json),E("Source","NovelAI Diffusion")};
        if(description is not null) entries.Add(E("Description",description));
        return FlatMetadataCandidate.Parse(entries);
    }
    private static void Require(bool ok,string name)
    { if(!ok) throw new InvalidOperationException("Flat metadata #818: "+name); }

    internal static void Run()
    {
        const string info = """
            日本語, portrait, <lora:a/style:0.8>, <lora:b/style:-0.2:0.5>
            second line
            Negative prompt: blur
            jpeg artifacts
            Steps: 25, Sampler: Euler a, Schedule type: Karras, CFG scale: 7.5, Seed: 18446744073709551615, Size: 512x768, Model: "folder/model, v2", Model hash: abc123, Hires prompt: "new, prompt <lora:a/style:0>", Hires steps: 12, Lora hashes: "a: 123, b: 456", Other: "quoted \"value\""
            """;
        var a=A(info);
        Require(a.Format=="a1111-compatible" && a.Status=="recognized","recognized shared format");
        Require(a.Positive!.Contains("second line",StringComparison.Ordinal) && a.Negative=="blur\njpeg artifacts","multiline polarity");
        Require(a.Seed==ulong.MaxValue && a.Steps==25 && a.Cfg==7.5 && a.Width==512 && a.Height==768,"typed max uint64");
        Require(a.Model=="folder/model, v2" && a.ModelHash=="abc123" && a.Scheduler=="Karras","quoted model and schedule");
        Require(a.Loras.Count==3 && a.Loras[0].Name=="a/style" && a.Loras[1].Name=="b/style" &&
            a.Loras[1].Arguments.SequenceEqual(["-0.2","0.5"]) && a.Loras[2].Origin=="Hires prompt","LoRA declarations with raw args and stage");
        Require(a.Fields.Single(f=>f.Key=="Other").Value=="quoted \"value\"" &&
            a.Fields.Single(f=>f.Key=="Lora hashes").Value=="a: 123, b: 456" && a.RawEntries.Single().Text==info,"quoted extensions and raw");
        Require(A(info.Replace("Seed: 18446744073709551615","Seed: 18446744073709551616",StringComparison.Ordinal)).Seed is null,"seed overflow");
        var d=A(info.Replace("Seed: 18446744073709551615","Seed: 1, Seed: 2",StringComparison.Ordinal));
        Require(d.Status=="partial" && d.Seed is null && d.Fields.Count(f=>f.Key=="Seed")==2,"duplicate typed field not guessed");
        Require(A("portrait\nSteps: 20, Sampler: Euler, CFG scale: 7, Seed: 1, Size: 512x512").Negative is null,"missing negative distinct from empty");
        Require(A("portrait\nNegative prompt:\nSteps: 20, Sampler: Euler, CFG scale: 7, Seed: 1, Size: 512x512").Negative=="","explicit empty negative");
        Require(A("text: a, color: red, style: ink").Status=="partial","ordinary colon text not generation settings");
        Require(A(info.Replace("Model: \"folder/model, v2\"","Model: \"unterminated",StringComparison.Ordinal)).Status=="partial","malformed quoted value");
        Require(A(info.Replace("Schedule type: Karras","Schedule type: Karras, Scheduler: normal",StringComparison.Ordinal)).Scheduler is null,"conflicting scheduler");
        Require(FlatMetadataCandidate.Parse([E("parameters",info),E("parameters",info)]).Status=="ambiguous","duplicate container keys");
        Require(FlatMetadataCandidate.Parse([E("parameters",info),E("prompt","{}")]).Status=="ambiguous","mixed families");
        const string legacy = """{"prompt":"portrait","uc":"blur","seed":42,"steps":28,"scale":5,"sampler":"k_euler","noise_schedule":"karras","width":832,"height":1216}""";
        var n=N(legacy,"portrait");
        Require(n.Status=="recognized" && n.Positive=="portrait" && n.Negative=="blur" && n.Seed==42 &&
            n.Cfg==5 && n.Width==832 && n.Height==1216 && n.Scheduler=="karras","NovelAI legacy");
        const string v4 = """
            {"prompt":"scene","uc":"blur","seed":18446744073709551615,"steps":28,"scale":5,"sampler":"k_euler",
            "v4_prompt":{"caption":{"base_caption":"scene","char_captions":[{"char_caption":"red hair","centers":[{"x":0.2,"y":0.8}]},{"char_caption":"blue hair","centers":[]}]}},
            "v4_negative_prompt":{"caption":{"base_caption":"blur","char_captions":[{"char_caption":"hat","centers":[]}]}}}
            """;
        var v=N(v4,"scene");
        Require(v.Status=="recognized" && v.Seed==ulong.MaxValue && v.Characters.Count==3 &&
            v.Characters[0].Role=="positive" && v.Characters[0].Index==0 &&
            v.Characters[0].RawJson.Contains("centers",StringComparison.Ordinal) &&
            v.Characters[2].Role=="negative" && v.Characters[2].Text=="hat","structured captions and position raw");
        var conflict=N(v4.Replace("\"base_caption\":\"scene\"","\"base_caption\":\"different\"",StringComparison.Ordinal),"scene");
        Require(conflict.Status=="partial" && conflict.Positive=="different" && conflict.Issues.Any(x=>x.Contains("differ",StringComparison.Ordinal)),"structured conflict explicit");
        Require(N(legacy,"other").Status=="partial" && N(legacy,"other").Positive is null,"legacy conflict not chosen");
        Require(N("""{"seed":1,"seed":2}""").Status=="invalid" &&
            N("""{"v4_prompt":{"caption":{"base_caption":"x","base_caption":"y"}}}""").Status=="invalid","duplicate JSON key");
        Require(N("{").Status=="invalid","malformed JSON");
        Require(FlatMetadataCandidate.Parse([E("Comment",legacy)]).Status=="missing","no NovelAI marker");
        Require(FlatMetadataCandidate.Parse([E("Software","NovelAI"),E("Comment",legacy),E("Comment",legacy)]).Status=="ambiguous","duplicate NovelAI Comment");
        using var cts=new CancellationTokenSource();
        cts.Cancel();
        try { _=FlatMetadataCandidate.Parse([E("parameters",info)],cts.Token); throw new InvalidOperationException("Cancellation lost."); }
        catch(OperationCanceledException) { }
        Console.WriteLine("[metadata-818-flat] golden assertions passed; synthetic format candidate");
    }
}
