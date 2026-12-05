namespace Lumine.Image.MetadataExperiment;

internal static class ComfyGraphComparison
{
    // Generated API graph, not UI workflow. Literal strings and links are synthetic.
    private const string Graph = """
        {
          "ck":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"folder/base.safetensors"}},
          "l1":{"class_type":"LoraLoader","inputs":{"model":["ck",0],"clip":["ck",1],"lora_name":"a/style.safetensors","strength_model":0.8,"strength_clip":-0.2}},
          "l2":{"class_type":"LoraLoaderModelOnly","inputs":{"model":["l1",0],"lora_name":"b/style.safetensors","strength_model":0}},
          "p":{"class_type":"CLIPTextEncode","inputs":{"text":"日本語, portrait","clip":["l1",1]}},
          "p2":{"class_type":"CLIPTextEncode","inputs":{"text":"blue sky","clip":["ck",1]}},
          "pc":{"class_type":"ConditioningCombine","inputs":{"conditioning_1":["p",0],"conditioning_2":["p2",0]}},
          "n":{"class_type":"CLIPTextEncode","inputs":{"text":"blur","clip":["ck",1]}},
          "unused":{"class_type":"CLIPTextEncode","inputs":{"text":"unconnected","clip":["ck",1]}},
          "latent":{"class_type":"EmptyLatentImage","inputs":{"width":512,"height":768}},
          "s":{"class_type":"KSampler","inputs":{"model":["l2",0],"positive":["pc",0],"negative":["n",0],"latent_image":["latent",0],"seed":18446744073709551615,"steps":25,"cfg":7.5,"sampler_name":"euler","scheduler":"normal","denoise":1}},
          "d":{"class_type":"VAEDecode","inputs":{"samples":["s",0],"vae":["ck",2]}},
          "save":{"class_type":"SaveImage","inputs":{"images":["d",0],"filename_prefix":"x"}}
        }
        """;
    private static PngTextEntry Entry(string key, string text) => new(key,text,"iTXt",0,false,"","");
    private static GraphResult Parse(string s) => ComfyGraphCandidate.Parse([Entry("prompt",s),Entry("workflow","{\"nodes\":[]}")]);
    private static void Require(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("Comfy graph #818: " + name);
    }

    internal static void Run()
    {
        var r = Parse(Graph);
        Require(r.Status == "recognized" && r.RawPrompt == Graph && r.RawWorkflows.Count == 1, "raw contract");
        var s = r.Stages.Single();
        Require(s.Seed == ulong.MaxValue && s.Steps == 25 && s.Cfg == 7.5 && s.Sampler == "euler" && s.Scheduler == "normal", "uint64 and sampler");
        Require(s.Positive.Select(t=>t.Text).SequenceEqual(["日本語, portrait","blue sky"]) &&
            s.Negative.Single().Text == "blur", "positive vs negative and exclude unused");
        Require(s.Models.All(m=>m.Name=="folder/base.safetensors") &&
            s.Models.Select(m=>m.Role).Distinct().Count()==3, "checkpoint role");
        Require(s.Loras.Any(l=>l.Name=="a/style.safetensors" && l.Role=="model" && l.Strength==0.8) &&
            s.Loras.Any(l=>l.Name=="a/style.safetensors" && l.Role=="positive_clip" && l.Strength==-0.2) &&
            s.Loras.Any(l=>l.Name=="b/style.safetensors" && l.Strength==0) &&
            s.Loras.All(l=>l.Role!="negative_clip"), "LoRA path, role, zero and distinct names");
        Require(r.Outputs.Single().StageIds.SequenceEqual(["s"]), "save path");
        Require(s.DeclaredLatentSize==new GraphLatentSize("latent",512,768),"direct latent dimensions, not final output size");
        var dynamicSize=Parse(Graph.Replace("\"width\":512","\"width\":[\"unused\",0]",StringComparison.Ordinal));
        Require(dynamicSize.Status=="partial" && dynamicSize.Stages.Single().DeclaredLatentSize is null,"dynamic size not guessed");
        var disconnectedSize=Parse(Graph.Replace("\"latent_image\":[\"latent\",0]","\"latent_image\":[\"missing\",0]",StringComparison.Ordinal));
        Require(disconnectedSize.Status=="partial" && disconnectedSize.Stages.Single().DeclaredLatentSize is null,"disconnected size not guessed");
        // Original #206 parser_test.go's semantic fixture, including its intentionally
        // incomplete links. Preserve raw and observed literals but never guess a checkpoint.
        const string legacy = """
        {"1":{"class_type":"CheckpointLoaderSimple","inputs":{"ckpt_name":"myIllustriousXL.safetensors"}},
        "2":{"class_type":"CLIPTextEncode","inputs":{"text":"1girl, white hair, <lora:style:0.8>"}},
        "3":{"class_type":"CLIPTextEncode","inputs":{"text":"lowres, watermark"}},
        "4":{"class_type":"EmptyLatentImage","inputs":{"width":1024,"height":1536}},
        "5":{"class_type":"LoraLoader","inputs":{"lora_name":"style.safetensors","strength_model":0.75,"trigger_words":"style_trigger, dramatic_light"}},
        "6":{"class_type":"KSampler","inputs":{"seed":123456789012345,"steps":28,"cfg":5.5,"sampler_name":"dpmpp_2m","scheduler":"karras","positive":["2",0],"negative":["3",0],"latent_image":["4",0],"model":["5",0]}}}
        """;
        var old=Parse(legacy);var oldStage=old.Stages.Single();
        Require(old.Status=="partial" && old.RawPrompt==legacy && old.Outputs.Count==0,"legacy partial/no output");
        Require(oldStage.Seed==123456789012345UL && oldStage.Steps==28 && oldStage.Cfg==5.5 &&
            oldStage.Sampler=="dpmpp_2m" && oldStage.Scheduler=="karras","legacy numeric literals");
        Require(oldStage.Positive.Single().Text=="1girl, white hair, <lora:style:0.8>" &&
            oldStage.Negative.Single().Text=="lowres, watermark","legacy polarity");
        Require(oldStage.Models.Count==0 && oldStage.Loras.Single().Name=="style.safetensors" &&
            oldStage.Loras.Single().Strength==0.75 && oldStage.DeclaredLatentSize==new GraphLatentSize("4",1024,1536),
            "legacy connected declarations only");
        var legacyDocument=UnifiedMetadataCandidate.Build(new SourceStamp(1,1,1,legacy.Length,0,null),"png",[Entry("prompt",legacy)]);
        Require(legacyDocument.Stages.Single().Scope==ProjectionScope.Unassociated &&
            legacyDocument.Stages.Single().Width is null && legacyDocument.Stages.Single().Height is null &&
            legacyDocument.RawText.Single().Text.Contains("style_trigger, dramatic_light",StringComparison.Ordinal),
            "legacy raw trigger evidence, no guessed output dimensions");
        Console.WriteLine("[metadata-818-legacy] old #206 Comfy graph compatibility and conservative partial passed");

        var advanced = """
        ,"s2":{"class_type":"KSamplerAdvanced","inputs":{"model":["ck",0],"positive":["p2",0],"negative":["n",0],"latent_image":["s",0],"noise_seed":42,"add_noise":"disable","steps":30,"cfg":5,"sampler_name":"euler","scheduler":"normal","start_at_step":10,"end_at_step":30,"return_with_leftover_noise":"disable"}}
        """;
        var multi = Parse(Graph.TrimEnd()[..^1].Replace("\"samples\":[\"s\",0]", "\"samples\":[\"s2\",0]", StringComparison.Ordinal)+advanced+"}");
        Require(multi.Status=="recognized" && multi.Outputs.Single().StageIds.SequenceEqual(["s","s2"]) &&
            multi.Stages.Single(t=>t.NodeId=="s2").AddNoise=="disable" &&
            multi.Stages.Single(t=>t.NodeId=="s2").StartAtStep==10, "multi-stage advanced");
        var ambiguous = Parse(Graph.TrimEnd()[..^1]+",\"save2\":{\"class_type\":\"SaveImage\",\"inputs\":{\"images\":[\"d\",0]}}}");
        Require(ambiguous.Status=="partial" && ambiguous.Outputs.Count==2, "multiple outputs not selected");
        var custom = Parse(Graph.Replace("\"class_type\":\"ConditioningCombine\"", "\"class_type\":\"UnknownCustom\"",StringComparison.Ordinal));
        Require(custom.Status=="partial" && custom.Stages.Single().Positive.Count==0 && custom.Stages.Single().Negative.Single().Text=="blur", "unknown custom node");
        var cycle = Parse(Graph.Replace("\"conditioning_1\":[\"p\",0]", "\"conditioning_1\":[\"pc\",0]",StringComparison.Ordinal));
        Require(cycle.Status=="partial" && cycle.Stages.Single().Issues.Any(i=>i.Contains("Cycle",StringComparison.Ordinal)), "cycle bounded");
        var slot = Parse(Graph.Replace("\"negative\":[\"n\",0]", "\"negative\":[\"n\",1]",StringComparison.Ordinal));
        Require(slot.Status=="partial" && slot.Stages.Single().Negative.Count==0, "invalid output slot");
        var dynamic = Parse(Graph.Replace("18446744073709551615","[\"unknown\",0]",StringComparison.Ordinal));
        Require(dynamic.Status=="partial" && dynamic.Stages.Single().Seed is null, "dynamic seed");
        var wrongSeed = Parse(Graph.Replace("18446744073709551615","18446744073709551616",StringComparison.Ordinal));
        Require(wrongSeed.Status=="partial" && wrongSeed.Stages.Single().Seed is null, "uint64 overflow");
        var missing = ComfyGraphCandidate.Parse([Entry("workflow","{}")]);
        Require(missing.Status=="missing" && missing.RawWorkflows.Count==1, "UI graph not API graph");
        var duplicate = ComfyGraphCandidate.Parse([Entry("prompt",Graph),Entry("prompt",Graph)]);
        Require(duplicate.Status=="ambiguous" && duplicate.Stages.Count==0, "duplicate chunks");
        Require(Parse("{\"a\":{\"class_type\":\"KSampler\",\"inputs\":{\"seed\":1,\"seed\":2}}}").Status=="invalid", "duplicate JSON input");
        Require(Parse("{").Status=="invalid", "malformed JSON");
        // A small DAG can repeatedly reference one large prompt. The source stays
        // below the 1MiB input limit, but the projected literals exceed 8MiB.
        string largeText=new('x',256*1024);
        string repeated=Graph.Replace("日本語, portrait",largeText,StringComparison.Ordinal).TrimEnd()[..^1];
        const string stageTemplate="""
            ,"repID":{"class_type":"KSampler","inputs":{"model":["ck",0],"positive":["p",0],"negative":["n",0],"latent_image":["latent",0],"seed":42,"steps":25,"cfg":7,"sampler_name":"euler","scheduler":"normal","denoise":1}}
            """;
        var builder=new System.Text.StringBuilder(repeated);
        for(int i=0;i<40;i++)builder.Append(stageTemplate.Replace("repID","rep"+i.ToString(System.Globalization.CultureInfo.InvariantCulture),StringComparison.Ordinal));
        builder.Append('}');
        string amplified=builder.ToString();
        Require(System.Text.Encoding.UTF8.GetByteCount(amplified)<BoundedPngTextReader.MaxDecodedText,"fanout source below input budget");
        var bounded=Parse(amplified);
        Require(bounded.Status=="invalid" && bounded.Stages.Count==0 && bounded.RawPrompt==amplified &&
            bounded.Issues.Any(s=>s.Contains("repeated literal budget",StringComparison.Ordinal)),"fanout rejected before projection");
        var oversizedKind=Parse(Graph.Replace("ConditioningCombine",new string('x',257),StringComparison.Ordinal));
        Require(oversizedKind.Status=="invalid" && oversizedKind.Stages.Count==0,"oversized node type rejected");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try { _ = ComfyGraphCandidate.Parse([Entry("prompt",Graph)],cts.Token); throw new InvalidOperationException("Cancellation lost."); }
        catch(OperationCanceledException) { }
        Console.WriteLine("[metadata-818-graph] all graph assertions passed (including fanout and node type bounds); synthetic graph candidate, no product adoption");
    }
}
