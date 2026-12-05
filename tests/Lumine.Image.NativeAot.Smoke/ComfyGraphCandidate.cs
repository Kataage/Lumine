using System.Text;
using System.Text.Json;

namespace Lumine.Image.MetadataExperiment;

// Research contract. Values are observed literals, not proof of executed nodes.
internal sealed record GraphText(string NodeId, string Text);
internal sealed record GraphModel(string NodeId, string Name, string Role);
internal sealed record GraphLora(string NodeId, string Name, string Role, double? Strength);
// Directly linked empty-latent declaration, NOT the final output pixel dimensions.
internal sealed record GraphLatentSize(string NodeId,int Width,int Height);
internal sealed record GraphStage(
    string NodeId, string ClassType, ulong? Seed, string? AddNoise, int? Steps,
    double? Cfg, string? Sampler, string? Scheduler, double? Denoise,
    int? StartAtStep, int? EndAtStep, string? ReturnWithLeftoverNoise,
    IReadOnlyList<GraphText> Positive, IReadOnlyList<GraphText> Negative,
    IReadOnlyList<GraphModel> Models, IReadOnlyList<GraphLora> Loras,
    IReadOnlyList<string> Issues, GraphLatentSize? DeclaredLatentSize = null);
internal sealed record GraphOutput(string NodeId, IReadOnlyList<string> StageIds, bool Partial);
internal sealed record GraphResult(
    string Status, string? RawPrompt, IReadOnlyList<string> RawWorkflows,
    IReadOnlyList<GraphStage> Stages, IReadOnlyList<GraphOutput> Outputs,
    IReadOnlyList<string> Issues);

internal static class ComfyGraphCandidate
{
    private const int MaxNodes = 2048;
    private const int MaxSamplers = 128;
    private const int MaxOutputNodes = 128;
    private const int MaxWalkDepth = 64;
    private const int MaxWalkVisits = 8192;
    private sealed record Node(string Id, string Kind, JsonElement Inputs);
    private sealed class Context(Dictionary<string, Node> nodes, CancellationToken token)
    {
        private int visits;
        // Bound repeated literal expansion *during* graph traversal, before creating
        // lists or unified projections. Cache each JSON string by element identity.
        // Counting UTF-8 bytes per use also bounds downstream repeated serialization.
        private const long MaxLiteralUseBytes = 8L * 1024 * 1024;
        private long literalUseBytes;
        private readonly Dictionary<JsonElement,(string Text,int Bytes)> strings = new();

        private (string Text,int Bytes)? CachedString(JsonElement element)
        {
            if(element.ValueKind!=JsonValueKind.String)return null;
            if(!strings.TryGetValue(element,out var value))
            {
                string text=element.GetString()!;
                value=(text,Encoding.UTF8.GetByteCount(text));
                strings.Add(element,value);
            }
            return value;
        }

        internal string? Literal(Node node,string key)
        {
            token.ThrowIfCancellationRequested();
            var value=CachedString(Get(node.Inputs,key));
            if(value is null)return null;
            literalUseBytes+=value.Value.Bytes;
            if(literalUseBytes>MaxLiteralUseBytes)
                throw new InvalidDataException("Graph repeated literal budget exceeded.");
            return value.Value.Text;
        }
        internal bool Enter(string id, int depth, HashSet<string> path, List<string> issues)
        {
            token.ThrowIfCancellationRequested();
            if (++visits > MaxWalkVisits)
                throw new InvalidDataException("Graph traversal budget exceeded.");
            if (depth > MaxWalkDepth || !path.Add(id))
            {
                issues.Add("Cycle or path depth exceeded: " + id);
                return false;
            }
            return true;
        }

        internal bool Resolve(JsonElement value, out Node node, out int slot, List<string> issues)
        {
            node = null!;
            slot = -1;
            if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() == 2 &&
                value[0].ValueKind == JsonValueKind.String &&
                value[1].ValueKind == JsonValueKind.Number &&
                value[1].TryGetInt32(out slot) && slot >= 0 &&
                CachedString(value[0]) is { } reference &&
                reference.Text.Length is >= 1 and <= 128 &&
                nodes.TryGetValue(reference.Text, out var found))
            {
                node = found;
                return true;
            }
            issues.Add("Missing, dynamic or invalid graph link.");
            return false;
        }
    }

    internal static GraphResult Parse(IReadOnlyList<PngTextEntry> entries, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var prompts = entries.Where(e => e.Keyword == "prompt").Select(e => e.Text).ToArray();
        var workflows = entries.Where(e => e.Keyword == "workflow").Select(e => e.Text).ToArray();
        if (prompts.Length != 1)
            return new(prompts.Length == 0 ? "missing" : "ambiguous", null, workflows, [], [],
                prompts.Length == 0 ? ["No API prompt graph. UI workflow alone is not executable metadata."] :
                ["Duplicate prompt chunks; no graph selected."]);
        string raw = prompts[0];
        try
        {
            if (Encoding.UTF8.GetByteCount(raw) > BoundedPngTextReader.MaxDecodedText)
                throw new InvalidDataException("Graph text budget exceeded.");
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 64 });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("API prompt must be an object.");
            var nodes = new Dictionary<string, Node>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                token.ThrowIfCancellationRequested();
                if (nodes.Count >= MaxNodes || property.Name.Length is < 1 or > 128 ||
                    property.Value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Node count, identifier or shape invalid.");
                UniqueKeys(property.Value);
                var kind = GetString(property.Value, "class_type");
                var inputs = Get(property.Value, "inputs");
                if (string.IsNullOrEmpty(kind) || kind.Length > 256 || inputs.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Missing class_type or inputs.");
                UniqueKeys(inputs);
                if (!nodes.TryAdd(property.Name, new(property.Name, kind, inputs)))
                    throw new InvalidDataException("Duplicate node identifier.");
            }
            var context = new Context(nodes, token);
            var samplers = nodes.Values.Where(n => IsSampler(n.Kind)).ToArray();
            var saves = nodes.Values.Where(n => n.Kind == "SaveImage").ToArray();
            if (samplers.Length > MaxSamplers || saves.Length > MaxOutputNodes)
                throw new InvalidDataException("Stage/output budget exceeded.");
            var stages = new List<GraphStage>();
            var outputs = new List<GraphOutput>();
            var issues = new List<string>();
            foreach (var sampler in samplers)
                stages.Add(ReadStage(context, sampler));
            foreach (var save in saves)
            {
                var stageIds = new List<string>();
                var local = new List<string>();
                WalkImage(context, Get(save.Inputs, "images"), stageIds, local, new(StringComparer.Ordinal), 0);
                if (local.Count != 0) issues.AddRange(local.Select(s => save.Id + ": " + s));
                outputs.Add(new(save.Id, stageIds.AsReadOnly(), local.Count != 0 || stageIds.Count == 0));
            }
            if (stages.Count == 0) issues.Add("No recognized sampler.");
            if (outputs.Count == 0) issues.Add("No recognized SaveImage output.");
            if (outputs.Count > 1) issues.Add("Multiple outputs; metadata cannot identify the particular saved image.");
            if (stages.Any(s => !outputs.Any(o => o.StageIds.Contains(s.NodeId))))
                issues.Add("Unassociated sampler candidates exist; do not index them as confirmed output metadata.");
            return new(issues.Count == 0 && stages.All(s => s.Issues.Count == 0) &&
                outputs.All(o => !o.Partial) ? "recognized" : "partial",
                raw, workflows, stages.AsReadOnly(), outputs.AsReadOnly(), issues.AsReadOnly());
        }
        catch (JsonException)
        {
            return new("invalid", raw, workflows, [], [], ["Invalid API prompt JSON or depth limit."]);
        }
        catch (InvalidDataException e)
        {
            return new("invalid", raw, workflows, [], [], [e.Message]);
        }
    }

    private static GraphStage ReadStage(Context c, Node n)
    {
        var issues = new List<string>();
        var positive = new List<GraphText>();
        var negative = new List<GraphText>();
        var models = new List<GraphModel>();
        var loras = new List<GraphLora>();
        var input = n.Inputs;
        WalkCondition(c, Get(input, "positive"), "positive_clip", positive, models, loras, issues, new(StringComparer.Ordinal), 0);
        WalkCondition(c, Get(input, "negative"), "negative_clip", negative, models, loras, issues, new(StringComparer.Ordinal), 0);
        WalkModel(c, Get(input, "model"), "model", models, loras, issues, new(StringComparer.Ordinal), 0);
        bool advanced = n.Kind == "KSamplerAdvanced";
        ulong? seed = U64(input, advanced ? "noise_seed" : "seed");
        int? steps = Int(input, "steps");
        double? cfg = Number(input, "cfg");
        string? sampler = c.Literal(n, "sampler_name"), scheduler = c.Literal(n, "scheduler");
        string? addNoise = advanced ? c.Literal(n, "add_noise") : null;
        double? denoise = advanced ? null : Number(input, "denoise");
        int? start = advanced ? Int(input, "start_at_step") : null, end = advanced ? Int(input, "end_at_step") : null;
        string? leftover = advanced ? c.Literal(n, "return_with_leftover_noise") : null;
        if (seed is null || steps is null or <= 0 || cfg is null || sampler is null || scheduler is null ||
            (!advanced && denoise is null) || (advanced && (addNoise is not ("enable" or "disable") ||
            start is null || end is null || leftover is not ("enable" or "disable"))))
            issues.Add("Missing or dynamic sampler literals; no default guessed.");
        GraphLatentSize? latentSize=null;
        // Only a direct standard EmptyLatentImage link is evidence of declared initial dimensions.
        // Do not infer final dimensions or propagate through resize, img2img or custom nodes.
        if(c.Resolve(Get(input,"latent_image"),out var latent,out int latentSlot,issues))
        {
            if(latentSlot==0 && latent.Kind=="EmptyLatentImage")
            {
                int? width=Int(latent.Inputs,"width"),height=Int(latent.Inputs,"height");
                if(width is >0 && height is >0)latentSize=new(latent.Id,width.Value,height.Value);
                else issues.Add("Missing or dynamic empty latent dimensions: "+latent.Id);
            }
        }
        return new(n.Id, n.Kind, seed, addNoise, steps, cfg, sampler, scheduler, denoise, start, end, leftover,
            positive.Distinct().ToArray(), negative.Distinct().ToArray(), models.Distinct().ToArray(),
            loras.Distinct().ToArray(), issues.AsReadOnly(),latentSize);
    }

    private static void WalkCondition(Context c, JsonElement link, string role, List<GraphText> texts,
        List<GraphModel> models, List<GraphLora> loras, List<string> issues, HashSet<string> path, int depth)
    {
        if (!c.Resolve(link, out var n, out int slot, issues) || !c.Enter(n.Id, depth, path, issues)) return;
        try
        {
            if (slot != 0) { issues.Add("Unknown conditioning slot: " + n.Id); return; }
            if (n.Kind == "CLIPTextEncode")
            {
                string? value = c.Literal(n, "text");
                if (value is null) issues.Add("Dynamic text: " + n.Id);
                else texts.Add(new(n.Id, value));
                WalkModel(c, Get(n.Inputs, "clip"), role, models, loras, issues, new(StringComparer.Ordinal), depth + 1);
            }
            else if (n.Kind == "ConditioningCombine")
            {
                WalkCondition(c, Get(n.Inputs, "conditioning_1"), role, texts, models, loras, issues, path, depth+1);
                WalkCondition(c, Get(n.Inputs, "conditioning_2"), role, texts, models, loras, issues, path, depth+1);
            }
            else issues.Add("Unknown conditioning node: " + n.Id + " (" + n.Kind + ")");
        }
        finally { path.Remove(n.Id); }
    }

    private static void WalkModel(Context c, JsonElement link, string role, List<GraphModel> models,
        List<GraphLora> loras, List<string> issues, HashSet<string> path, int depth)
    {
        if (!c.Resolve(link, out var n, out int slot, issues) || !c.Enter(n.Id, depth, path, issues)) return;
        try
        {
            bool model = role == "model";
            if (slot != (model ? 0 : 1)) { issues.Add("Unknown model/CLIP slot: " + n.Id); return; }
            if (n.Kind == "CheckpointLoaderSimple")
            {
                var name = c.Literal(n, "ckpt_name");
                if (name is null) issues.Add("Dynamic checkpoint: " + n.Id);
                else models.Add(new(n.Id, name, role));
            }
            else if (n.Kind == "LoraLoader" || (model && n.Kind == "LoraLoaderModelOnly"))
            {
                var name = c.Literal(n, "lora_name");
                var strength = Number(n.Inputs, model ? "strength_model" : "strength_clip");
                if (name is null || strength is null) issues.Add("Dynamic LoRA: " + n.Id);
                if (name is not null) loras.Add(new(n.Id, name, role, strength));
                WalkModel(c, Get(n.Inputs, model ? "model" : "clip"), role, models, loras, issues, path, depth+1);
            }
            else issues.Add("Unknown model/CLIP node: " + n.Id + " (" + n.Kind + ")");
        }
        finally { path.Remove(n.Id); }
    }

    private static void WalkImage(Context c, JsonElement link, List<string> stages, List<string> issues,
        HashSet<string> path, int depth)
    {
        if (!c.Resolve(link, out var n, out int slot, issues) || !c.Enter(n.Id, depth, path, issues)) return;
        try
        {
            if (slot != 0 || n.Kind is not ("VAEDecode" or "VAEDecodeTiled"))
            {
                issues.Add("Unknown output path: " + n.Id);
                return;
            }
            WalkLatent(c, Get(n.Inputs, "samples"), stages, issues, path, depth+1);
        }
        finally { path.Remove(n.Id); }
    }

    private static void WalkLatent(Context c, JsonElement link, List<string> stages, List<string> issues,
        HashSet<string> path, int depth)
    {
        if (!c.Resolve(link, out var n, out int slot, issues) || !c.Enter(n.Id, depth, path, issues)) return;
        try
        {
            if (slot != 0) { issues.Add("Unknown latent slot: " + n.Id); return; }
            if (IsSampler(n.Kind))
            {
                WalkLatent(c, Get(n.Inputs, "latent_image"), stages, issues, path, depth+1);
                if (!stages.Contains(n.Id)) stages.Add(n.Id);
            }
            else if (n.Kind is not ("EmptyLatentImage" or "VAEEncode" or "VAEEncodeForInpaint"))
                issues.Add("Unknown latent path: " + n.Id);
        }
        finally { path.Remove(n.Id); }
    }

    private static bool IsSampler(string kind) => kind is "KSampler" or "KSamplerAdvanced";
    private static JsonElement Get(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) ? v : default;
    private static string? GetString(JsonElement obj, string name) =>
        Get(obj,name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static ulong? U64(JsonElement obj, string name) =>
        Get(obj,name) is { ValueKind: JsonValueKind.Number } v && v.TryGetUInt64(out var n) ? n : null;
    private static int? Int(JsonElement obj, string name) =>
        Get(obj,name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) ? n : null;
    private static double? Number(JsonElement obj, string name) =>
        Get(obj,name) is { ValueKind: JsonValueKind.Number } v && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
    private static void UniqueKeys(JsonElement obj)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in obj.EnumerateObject())
            if (!keys.Add(p.Name)) throw new InvalidDataException("Duplicate JSON key.");
    }
}
