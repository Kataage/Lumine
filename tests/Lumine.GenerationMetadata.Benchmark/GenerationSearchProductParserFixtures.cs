using Lumine.App;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

internal static partial class GenerationSearchContractSmoke
{
    // Pinned #818 API graph and advanced-stage fixture. Construct valid PNG
    // chunks, run the real reader/coordinator, publish the actual cache and
    // search the same catalog; no hand-authored MetadataDocument.
    private const string ProductGraph = """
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
    private const string ProductAdvanced = """
        ,"s2":{"class_type":"KSamplerAdvanced","inputs":{"model":["ck",0],"positive":["p2",0],"negative":["n",0],"latent_image":["s",0],"noise_seed":42,"add_noise":"disable","steps":30,"cfg":5,"sampler_name":"euler","scheduler":"normal","start_at_step":10,"end_at_step":30,"return_with_leftover_noise":"disable"}}
        """;

    internal static async Task CheckProductParserFixturesAsync(string parent,CancellationToken token)
    {
        void Require(bool ok,string detail){if(!ok)throw new InvalidOperationException("831 parser-backed "+detail);}
        string root=Path.Combine(parent,"parser-product-831");Directory.CreateDirectory(root);
        var db=new LibraryDatabase(Path.Combine(root,"catalog.db"));await db.InitializeAsync(token);
        var repo=new LibraryRepository(db);
        var library=await repo.RegisterLibraryAsync("Parser-backed product fixtures",root,token);
        var coordinator=new GenerationMetadataCoordinator(repo);
        byte[] empty=Fixtures.Create().Single(x=>x.Name=="missing.png").Bytes;
        byte[] P(params (string Key,string Text)[] entries)=>Fixtures.WithProductMetadata(empty,entries);
        string multi=ProductGraph.TrimEnd()[..^1].Replace("\"samples\":[\"s\",0]","\"samples\":[\"s2\",0]",StringComparison.Ordinal)+ProductAdvanced+"}";
        string outputs=ProductGraph.TrimEnd()[..^1]+",\"save2\":{\"class_type\":\"SaveImage\",\"inputs\":{\"images\":[\"d\",0]}}}";
        // Raw string literals preserve source line endings (CRLF on Windows).
        // Normalize before removing the final SaveImage node, and check the
        // fixture's exact anchor instead of passing -1 to a slice.
        string normalizedGraph=ProductGraph.ReplaceLineEndings("\n");
        int saveBoundary=normalizedGraph.LastIndexOf(",\n  \"save\":",StringComparison.Ordinal);
        Require(saveBoundary>=0,"SaveImage fixture boundary");
        string unassociated=normalizedGraph[..saveBoundary]+"}";
        const string flat="flat portrait, <lora:folder/style:0.6>\nNegative prompt: blur\nSteps: 25, Sampler: Euler, CFG scale: 7, Seed: 7, Size: 8x8, Model: folder/flat.safetensors, Model hash: abc123";
        const string novel="""
            {"seed":19,"steps":25,"width":8,"height":8,"scale":5,"sampler":"k_euler",
            "v4_prompt":{"caption":{"base_caption":"novel base","char_captions":[{"char_caption":"character-exclusive"}]}},
            "v4_negative_prompt":{"caption":{"base_caption":"novel negative","char_captions":[{"char_caption":"character-negative"}]}}}
            """;
        var fixtures=new (string Name,byte[] Bytes)[]
        {
            ("multi.png",P(("prompt",multi),("workflow","{\"nodes\":[]}"))),
            ("outputs.png",P(("prompt",outputs))),
            ("unassociated.png",P(("prompt",unassociated))),
            ("flat.png",P(("parameters",flat))),
            ("novel.png",P(("Software","NovelAI"),("Source","NovelAI label"),("Comment",novel))),
            ("mixed.png",P(("prompt",ProductGraph),("parameters",flat))),
            ("missing.png",empty),
            ("partial.png",P(("prompt",ProductGraph.Replace("\"class_type\":\"ConditioningCombine\"","\"class_type\":\"UnknownCustom\"",StringComparison.Ordinal))))
        };
        var documents=new List<MetadataDocument>();
        foreach(var item in fixtures)
        {
            string path=Path.Combine(root,item.Name);File.WriteAllBytes(path,item.Bytes);
            var info=new FileInfo(path);
            await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert(item.Name,info.Length,new DateTimeOffset(info.LastWriteTimeUtc))],token);
            var result=await coordinator.LoadAsync(library.Id,item.Name,token);
            Require(result.Status==GenerationMetadataLoadStatus.Stored&&result.Document is not null&&result.MetadataBytesRead>0,"stored "+item.Name);
            var d=result.Document!;
            Require(await repo.PublishGenerationSearchAsync(d.Source,item.Name,cancellationToken: token)==GenerationSearchPublishOutcome.Published,"publish "+item.Name);
            var cache=await repo.GetDiscoveredGenerationMetadataEntryAsync(d.Source,item.Name,token);
            Require(cache is not null,"persisted "+item.Name);
            // Small negative documents intentionally remain raw JSON under
            // the existing codec admission policy. Only the large graph
            // fixture is required to exercise compressed storage.
            if(item.Name=="multi.png")Require(cache!.IsCompressed,"compressed multi-stage");
            documents.Add(cache!.Document);
            Require(File.ReadAllBytes(path).SequenceEqual(item.Bytes),"original preserved");
        }
        var first=documents[0];
        Require(first.Status==MetadataStatus.Recognized&&first.Stages.Count==2&&
            first.Outputs.Single().StageIds.SequenceEqual(["s","s2"]),"multi-stage output");
        Require(first.Stages.All(x=>x.Scope==ProjectionScope.OutputCandidate),"output candidate, not execution");
        var stage=first.Stages.Single(x=>x.Id=="s");
        Require(stage.Models.Any(x=>x.Name=="folder/base.safetensors"&&x.Role=="model"&&x.Origin.NodeId=="ck"),"model role provenance");
        Require(stage.Loras.Any(x=>x.Name=="a/style.safetensors"&&x.Role=="positive_clip"&&x.Strength==-.2)&&
            stage.Loras.Any(x=>x.Name=="b/style.safetensors"&&x.Role=="model"&&x.Strength==0),"LoRA original path and strength");
        Require(documents[1].Status==MetadataStatus.Partial&&documents[1].Outputs.Count==2&&documents[1].Stages.All(x=>x.Scope==ProjectionScope.StageCandidate),"ambiguous output selection");
        Require(documents[2].Stages.Single().Scope==ProjectionScope.Unassociated,"unassociated graph");
        Require(documents[3].Stages.Single().Models.Single() is {Name:"folder/flat.safetensors",Hash:"abc123",Role:"declared-model"},"declared hash retained");
        Require(documents[4].Stages.Single().Prompts.Any(x=>x.CharacterIndex==0&&x.Text=="character-exclusive"),"structured character retained");
        Require(documents[5].Family==MetadataFamily.Mixed&&documents[5].Status==MetadataStatus.Ambiguous&&documents[5].Stages.Count==0,"competing families");
        Require(documents[6].Status==MetadataStatus.Missing&&documents[7].Status==MetadataStatus.Partial,"missing and partial");
        Query Q(params Term[] ts)=>new([ts]);
        Term seed42=new(Field.Seed,"42"),jp=new(Field.Positive,"日本",Match.Contains),style=new(Field.Lora,"a/style.safetensors",Role:"positive_clip");
        var queries=new[]{
            Q(seed42,jp),Q(seed42,jp) with {SameStage=false},Q(style),
            Q(style,new Term(Field.Seed,"18446744073709551615")),
            Q(new Term(Field.Lora,"b/style.safetensors",Role:"model")),
            Q(new Term(Field.Lora,"b/style.safetensors",Role:"positive_clip")),
            Q(new Term(Field.Model,"folder/base.safetensors",Role:"negative_clip")),
            Q(new Term(Field.Model,"base.safetensors")),
            Q(new Term(Field.Model,"abc123")),
            Q(new Term(Field.Model,"folder/flat.safetensors",Role:"declared-model")),
            Q(new Term(Field.Positive,"character-exclusive",Match.Contains)),
            Q(new Term(Field.Negative,"character-negative",Match.Contains)),
            Q(new Term(Field.Model,"NovelAI label",Role:"source-label")),
            Q(new Term(Field.Positive,"unconnected",Match.Contains)),
            Q(jp),Q(jp) with {IncludeUnassociated=true},
            Q(jp with {Exclude=true}),Q(style with {Exclude=true}) with {SameStage=false},
            new Query([[style],[new Term(Field.Seed,"19")]]),
            Q(jp) with {Family=MetadataFamily.Mixed}
        };
        Require(Evaluate(first,queries[0])!=Truth.True&&Evaluate(first,queries[1])==Truth.True,"independent same-stage contrast");
        Require(Evaluate(documents[2],queries[14])!=Truth.True&&Evaluate(documents[2],queries[15])==Truth.True,"independent association contrast");
        Require(Evaluate(documents[4],queries[10])!=Truth.True,"character not global");
        int checks=0;
        foreach(var q in queries)
        {
            var expected=documents.Where(d=>Evaluate(d,q)==Truth.True).Select(d=>d.Source.AssetId).Order().ToArray();
            var generation=new GenerationSearchQuery(q.Alternatives.Select(g=>(IReadOnlyList<GenerationSearchTerm>)
                g.Select(t=>new GenerationSearchTerm((GenerationSearchField)t.Field,t.Value,(GenerationSearchMatch)t.Match,t.Role,t.Exclude)).ToArray()).ToArray(),
                q.SameStage,q.IncludeUnassociated,q.Family,q.Status);
            var query=new AssetQuery{Generation=generation};
            Require((await repo.GetOrderedAssetIdsAsync(library.Id,query,token)).Order().SequenceEqual(expected),"actual typed IDs "+checks);
            Require(await repo.CountAssetsAsync(library.Id,query,token)==expected.Length,"actual typed count");
            var read=new List<long>();AssetQueryCursor? cursor=null;
            do
            {
                var page=await repo.GetAssetPageAsync(library.Id,query,2,cursor,token);
                read.AddRange(page.Items.Select(x=>x.Id));cursor=page.NextCursor;
                Require(read.Count<=expected.Length,"keyset bounded");
            }while(cursor is not null);
            Require(read.Order().SequenceEqual(expected),"actual keyset");checks++;
        }
        // Coverage can browse disabled and unsupported catalog assets without
        // treating them as parser Missing. Re-enable leaves current envelopes.
        await repo.UpsertAssetsAsync(library.Id,[new AssetUpsert("unsupported.gif",1,DateTimeOffset.UtcNow)],token);
        Require(await repo.CountAssetsAsync(library.Id,new AssetQuery{GenerationCoverage=GenerationSearchCoverage.UnsupportedFormat},token)==1,"unsupported format coverage");
        Require(await repo.SetLibraryEnabledAsync(library.Id,false,token),"disable");
        Require(await repo.CountAssetsAsync(library.Id,new AssetQuery{GenerationCoverage=GenerationSearchCoverage.DisabledLibrary},token)==9,"disabled coverage");
        Require(await repo.CountAssetsAsync(library.Id,new AssetQuery{Generation=new GenerationSearchQuery([],Status:MetadataStatus.Missing)},token)==0,"disabled not searchable");
        Require(await repo.SetLibraryEnabledAsync(library.Id,true,token),"enable");
        Require(await repo.CountAssetsAsync(library.Id,new AssetQuery{GenerationCoverage=GenerationSearchCoverage.Current},token)==8,"reenabled coverage");
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();
        var cancelQuery=new AssetQuery{Generation=new GenerationSearchQuery([[new GenerationSearchTerm(GenerationSearchField.Positive,"日本",GenerationSearchMatch.Contains)]])};
        try{await repo.CountAssetsAsync(library.Id,cancelQuery,cancelled.Token);throw new InvalidOperationException("cancelled count returned");}
        catch(OperationCanceledException){}
        Console.WriteLine($"[metadata-831-parser] PASS 8 actual PNG parser/cache fixtures, {checks} typed IDs/count/keyset cases, disabled/unsupported and pre-cancel");
    }
}
