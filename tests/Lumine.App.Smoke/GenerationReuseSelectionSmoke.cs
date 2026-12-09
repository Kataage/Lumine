using Lumine.Core.GenerationMetadata;

internal static class GenerationReuseSelectionSmoke
{
    internal static void Run()
    {
        var stamp = new SourceStamp(1, 2, 3, 4, 5, "test-identity");
        PngTextEntry Raw(string key, string value) => new(key, value, "iTXt", 42, false, "", "");
        MetadataDocument Doc(params PngTextEntry[] entries) => new(
            GenerationMetadataVersions.ContractVersion, GenerationMetadataVersions.ParserVersion,
            stamp, "png", MetadataFamily.ComfyGraph, MetadataStatus.Missing,
            entries, [], [], [], [], null, null);
        const string workflow = "{ \"version\": 0.4, \"nodes\": [{\"id\":1,\"type\":\"CustomNode\",\"widgets_values\":[\"日本語\"]}], \"links\":[] }\r\n";
        const string api = "{\"1\":{\"class_type\":\"CustomNode\",\"inputs\":{\"seed\":18446744073709551615}}}";
        var apiRaw = Raw("prompt", api);
        var document = Doc(Raw("workflow", workflow), apiRaw) with
        {
            Status = MetadataStatus.Partial,
            Graph = new("partial", api, [workflow], [], [], ["custom"])
        };
        GenerationReuseResult Select(MetadataDocument d, GenerationReuseKind k) =>
            GenerationReuseSelection.Select(d, stamp, k);
        void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidOperationException("Generation reuse #839: " + detail);
        }
        var ui = Select(document, GenerationReuseKind.ComfyWorkflow);
        Require(ui.Status == GenerationReuseStatus.Ready && ui.Payload?.Text == workflow &&
            ui.Payload.Origin.Offset == 42 && ui.Payload.Partial, "UI original text/provenance");
        Require(Select(document, GenerationReuseKind.ComfyApiPrompt).Payload?.Text == api,
            "API original uint64 literal");
        Require(Select(Doc(Raw("workflow", workflow)), GenerationReuseKind.ComfyWorkflow).Payload?.Text == workflow,
            "UI-only workflow may be reused without API graph");
        Require(Select(Doc(Raw("workflow", workflow), Raw("workflow", workflow)), GenerationReuseKind.ComfyWorkflow).Status
            == GenerationReuseStatus.Ambiguous, "identical duplicate rejected");
        Require(Select(document with { Family = MetadataFamily.Mixed }, GenerationReuseKind.ComfyWorkflow).Status
            == GenerationReuseStatus.Ambiguous, "competing families rejected");
        Require(Select(Doc(Raw("workflow", api)), GenerationReuseKind.ComfyWorkflow).Status
            == GenerationReuseStatus.Invalid, "API is not UI workflow");
        Require(Select(Doc(Raw("workflow", "{\"version\":1,\"nodes\":[{\"id\":1,\"type\":\"a\",\"type\":\"b\"}]}")),
            GenerationReuseKind.ComfyWorkflow).Status == GenerationReuseStatus.Invalid, "nested duplicate rejected");
        Require(Select(Doc(Raw("workflow", "{\"version\":2,\"nodes\":[]}")), GenerationReuseKind.ComfyWorkflow).Status
            == GenerationReuseStatus.Unsupported, "future workflow version");
        Require(Select(Doc(Raw("workflow", "{\"version\":1,\"nodes\":[")), GenerationReuseKind.ComfyWorkflow).Status
            == GenerationReuseStatus.Invalid, "truncated workflow");
        Require(Select(Doc(Raw("workflow", new string('x', GenerationReuseSelection.MaxUtf8Bytes + 1))),
            GenerationReuseKind.ComfyWorkflow).Status == GenerationReuseStatus.Invalid, "bounded payload");
        Require(Select(Doc(), GenerationReuseKind.ComfyApiPrompt).Status == GenerationReuseStatus.Missing, "missing");
        Require(GenerationReuseSelection.Select(document, stamp with { Revision = 4 },
            GenerationReuseKind.ComfyWorkflow).Status == GenerationReuseStatus.Stale, "stale stamp");
        var stage = new GenerationStage("s", ProjectionScope.OutputCandidate, null, null, null, null, null,
            null, null, [new("positive", "日本語", new("png", "prompt", 42, "p", "positive")),
                new("negative", "blur", new("png", "prompt", 42, "n", "negative"))], [], [], []);
        var projected = document with { Stages = [stage], Outputs = [new("save", ["s"], false)] };
        Require(Select(projected, GenerationReuseKind.PositivePrompt).Payload is
            { Text: "日本語", Origin.NodeId: "p", Partial: true }, "unique positive provenance");
        Require(Select(projected, GenerationReuseKind.NegativePrompt).Payload?.Text == "blur", "unique negative");
        Require(Select(projected with { Stages = [stage, stage with { Id = "other" }] },
            GenerationReuseKind.PositivePrompt).Status == GenerationReuseStatus.Ambiguous, "multiple stages rejected");
        Require(Select(projected with { Stages = [stage with { Prompts = [stage.Prompts[0], stage.Prompts[0]] }] },
            GenerationReuseKind.PositivePrompt).Status == GenerationReuseStatus.Ambiguous, "multiple conditioning nodes rejected");
        Require(Select(projected with { Outputs = [new("save", ["s"], true)] },
            GenerationReuseKind.PositivePrompt).Status == GenerationReuseStatus.Ambiguous, "partial output rejected");
        Require(Select(projected with { Stages = [stage with { Prompts = [stage.Prompts[0] with
            { Origin = new("png", "prompt", 43, "p", "positive") }] }] },
            GenerationReuseKind.PositivePrompt).Status == GenerationReuseStatus.Invalid, "mismatched provenance rejected");
        Console.WriteLine("[reuse-839-prompts] unique positive/negative, source provenance and ambiguous graph rejection passed");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        try
        {
            GenerationReuseSelection.Select(document, stamp, GenerationReuseKind.ComfyWorkflow, cts.Token);
            throw new InvalidOperationException("Canceled reuse was accepted.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("[reuse-839-selection] exact UI/API, missing, mixed, duplicate, malformed, future, bounded, stale and cancellation passed");
    }
}
