using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Lumine.Image.MetadataExperiment;

// Candidate only. "recognized" describes the supported format, not proof of actual execution.
internal sealed record InfotextField(string Key, string Value);
internal sealed record DeclaredLora(string Origin, string Name, IReadOnlyList<string> Arguments, string Raw);
internal sealed record CharacterCaption(string Role, int Index, string Text, string RawJson);
internal sealed record FlatMetadata(
    string Format, string Status, string? Positive, string? Negative,
    ulong? Seed, int? Steps, double? Cfg, string? Sampler, string? Scheduler,
    string? Model, string? ModelHash, int? Width, int? Height,
    IReadOnlyList<InfotextField> Fields, IReadOnlyList<DeclaredLora> Loras,
    IReadOnlyList<CharacterCaption> Characters, IReadOnlyList<PngTextEntry> RawEntries,
    IReadOnlyList<string> Issues);

internal static class FlatMetadataCandidate
{
    private const int MaxFields = 512;
    private const int MaxCharacters = 128;
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal static FlatMetadata Parse(IReadOnlyList<PngTextEntry> entries, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        // Container extraction already bounds entry count and text size. Check again at this boundary.
        if (entries.Count > BoundedPngTextReader.MaxChunks ||
            entries.Sum(e => (long)Encoding.UTF8.GetByteCount(e.Text)) > BoundedPngTextReader.MaxTotalText)
            throw new InvalidDataException("Metadata input budget exceeded.");
        var raw = entries.ToArray();
        var parameter = raw.Where(e => e.Keyword == "parameters").ToArray();
        var software = raw.Where(e => e.Keyword == "Software").ToArray();
        bool novel = software.Any(e => e.Text == "NovelAI");
        bool graph = raw.Any(e => e.Keyword == "prompt" || e.Keyword == "workflow");
        if ((novel && parameter.Length != 0) || (graph && (novel || parameter.Length != 0)))
            return Empty("mixed", "ambiguous", raw, "Conflicting metadata families; no preferred parser selected.");
        if (novel)
        {
            if (software.Length != 1)
                return Empty("novelai", "ambiguous", raw, "Duplicate Software marker.");
            return ParseNovel(raw, token);
        }
        if (parameter.Length > 1)
            return Empty("a1111-compatible", "ambiguous", raw, "Duplicate parameters chunks.");
        if (parameter.Length == 1) return ParseInfotext(raw, parameter[0].Text, token);
        return Empty("unknown", "missing", raw, "No supported flat metadata marker.");
    }

    private static FlatMetadata ParseInfotext(PngTextEntry[] raw, string text, CancellationToken token)
    {
        const string format = "a1111-compatible";
        // Only accept a final parameter line with explicit generation anchors. Do not treat
        // arbitrary colon-delimited prompt text as settings or apply the upstream UI defaults.
        if (Encoding.UTF8.GetByteCount(text) > BoundedPngTextReader.MaxDecodedText)
            return Empty(format, "invalid", raw, "Infotext size limit exceeded.");
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd();
        int lastBreak = normalized.LastIndexOf('\n');
        string tail = normalized[(lastBreak + 1)..];
        if (!TryFields(tail, token, out var fields) ||
            !fields.Any(f => f.Key == "Steps") ||
            !fields.Any(f => f.Key == "Sampler" || f.Key == "Seed") || fields.Count < 3)
            return Empty(format, "partial", raw, "No unambiguous supported final parameter line.");
        var issues = new List<string>();
        string? Value(string key)
        {
            var found = fields.Where(f => f.Key == key).ToArray();
            if (found.Length > 1) { issues.Add("Duplicate field: " + key); return null; }
            return found.Length == 1 ? found[0].Value : null;
        }
        // Keep unknown settings and duplicate fields in order even if typed values are unavailable.
        foreach (var group in fields.GroupBy(f => f.Key, StringComparer.Ordinal))
            if (group.Count() > 1) issues.Add("Duplicate raw field: " + group.Key);
        string body = lastBreak < 0 ? "" : normalized[..lastBreak];
        var positive = new List<string>();
        var negative = new List<string>();
        bool seenNegative = false;
        foreach (string line in body.Split('\n'))
        {
            token.ThrowIfCancellationRequested();
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("Negative prompt:", StringComparison.Ordinal))
            {
                if (seenNegative) issues.Add("Repeated negative prompt delimiter.");
                seenNegative = true;
                negative.Add(trimmed["Negative prompt:".Length..].TrimStart());
            }
            else if (seenNegative) negative.Add(line);
            else positive.Add(line);
        }
        string positiveText = string.Join("\n", positive).Trim();
        string? negativeText = seenNegative ? string.Join("\n", negative).Trim() : null;
        var seed = U64(Value("Seed"));
        var steps = PositiveInt(Value("Steps"));
        var cfg = Finite(Value("CFG scale"));
        var sampler = Value("Sampler");
        var scheduler = Value("Schedule type");
        var schedulerAlt = Value("Scheduler");
        if (scheduler is not null && schedulerAlt is not null && scheduler != schedulerAlt)
        { issues.Add("Conflicting scheduler fields."); scheduler = null; }
        else scheduler ??= schedulerAlt;
        var model = Value("Model");
        var modelHash = Value("Model hash");
        var size = Size(Value("Size"));
        if (seed is null || steps is null || cfg is null || string.IsNullOrWhiteSpace(sampler) ||
            size.Width is null || size.Height is null)
            issues.Add("Required literal missing or invalid; no default applied.");
        var loras = new List<DeclaredLora>();
        ReadLoras(positiveText, "positive", loras, issues, token);
        if (negativeText is not null) ReadLoras(negativeText, "negative", loras, issues, token);
        foreach (string key in new[] {"Hires prompt", "Hires negative prompt"})
        {
            var value = Value(key);
            if (value is not null) ReadLoras(value, key, loras, issues, token);
        }
        // Hires/refiner/extension settings stay in Fields. No effective second-stage inference.
        return new(format, issues.Count == 0 ? "recognized" : "partial", positiveText, negativeText,
            seed, steps, cfg, sampler, scheduler, model, modelHash, size.Width, size.Height,
            fields.AsReadOnly(), loras.AsReadOnly(), [], raw, issues.Distinct().ToArray());
    }

    private static bool TryFields(string line, CancellationToken token, out List<InfotextField> fields)
    {
        fields = new();
        int i = 0;
        while (i < line.Length)
        {
            token.ThrowIfCancellationRequested();
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            if (i == line.Length || fields.Count >= MaxFields) return false;
            int keyStart = i;
            while (i < line.Length && line[i] != ':' && line[i] != ',') i++;
            if (i == line.Length || line[i] != ':') return false;
            string key = line[keyStart..i].Trim();
            if (key.Length is < 1 or > 128 || !char.IsLetterOrDigit(key[0]) ||
                key.Any(c => !(char.IsLetterOrDigit(c) || c is ' ' or '_' or '-' or '/')))
                return false;
            i++;
            while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
            string value;
            if (i < line.Length && line[i] == '"')
            {
                int start = i++;
                bool closed = false;
                while (i < line.Length)
                {
                    if (line[i] == '\\') { i += 2; continue; }
                    if (line[i++] == '"') { closed = true; break; }
                }
                if (!closed || i > line.Length) return false;
                try
                {
                    using var document = JsonDocument.Parse(line[start..i]);
                    value = document.RootElement.GetString()!;
                }
                catch (JsonException) { return false; }
                while (i < line.Length && char.IsWhiteSpace(line[i])) i++;
                if (i < line.Length && line[i] != ',') return false;
            }
            else
            {
                int start = i;
                while (i < line.Length && line[i] != ',') i++;
                value = line[start..i].Trim();
            }
            fields.Add(new(key, value));
            if (i == line.Length) return true;
            if (line[i++] != ',' || i == line.Length) return false;
        }
        return fields.Count != 0;
    }

    private static void ReadLoras(string text, string origin, List<DeclaredLora> result,
        List<string> issues, CancellationToken token)
    {
        int position = 0;
        while (position < text.Length)
        {
            token.ThrowIfCancellationRequested();
            int start = text.IndexOf("<lora:", position, StringComparison.Ordinal);
            if (start < 0) return;
            int end = text.IndexOf('>', start + 6);
            if (end < 0) { issues.Add("Unterminated LoRA declaration."); return; }
            if (end - start > 4096 || result.Count >= MaxFields)
            { issues.Add("LoRA declaration budget exceeded."); return; }
            string literal = text[start..(end+1)];
            string[] args = text[(start+6)..end].Split(':');
            if (args.Length < 2 || string.IsNullOrWhiteSpace(args[0]) || args[0].Contains('<'))
                issues.Add("Unsupported LoRA declaration.");
            else
                result.Add(new(origin,args[0],args[1..],literal));
            position = end+1;
        }
    }

    private static FlatMetadata ParseNovel(PngTextEntry[] raw, CancellationToken token)
    {
        const string format = "novelai";
        var comments = raw.Where(e => e.Keyword == "Comment").ToArray();
        if (comments.Length != 1)
            return Empty(format, comments.Length == 0 ? "partial" : "ambiguous", raw,
                "Missing or duplicate NovelAI Comment.");
        if (Encoding.UTF8.GetByteCount(comments[0].Text) > BoundedPngTextReader.MaxDecodedText)
            return Empty(format, "invalid", raw, "NovelAI JSON size limit exceeded.");
        try
        {
            using var doc = JsonDocument.Parse(comments[0].Text, new JsonDocumentOptions { MaxDepth = 64 });
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Empty(format, "invalid", raw, "NovelAI Comment must be an object.");
            CheckUnique(root, token);
            var issues = new List<string>();
            string? Chunk(string key)
            {
                var values = raw.Where(e => e.Keyword == key).ToArray();
                if (values.Length > 1) { issues.Add("Duplicate chunk: " + key); return null; }
                return values.Length == 1 ? values[0].Text : null;
            }
            var fields = root.EnumerateObject().Select(p => new InfotextField(p.Name, p.Value.GetRawText())).ToArray();
            string? positive = Agree(Chunk("Description"), String(root,"prompt"), "legacy positive", issues);
            string? negative = String(root,"uc");
            var characters = new List<CharacterCaption>();
            positive = ReadCaption(root, "v4_prompt", "positive", positive, characters, issues, token);
            negative = ReadCaption(root, "v4_negative_prompt", "negative", negative, characters, issues, token);
            ulong? seed = Get(root,"seed") is { ValueKind:JsonValueKind.Number } sv && sv.TryGetUInt64(out var sn) ? sn : null;
            int? steps = NumberInt(root,"steps"), width = NumberInt(root,"width"), height = NumberInt(root,"height");
            double? cfg = Get(root,"scale") is { ValueKind:JsonValueKind.Number } cv && cv.TryGetDouble(out var cn) && double.IsFinite(cn) ? cn : null;
            string? sampler = String(root,"sampler"), scheduler = String(root,"noise_schedule");
            // Source is a label, not a local checkpoint path or verified model hash.
            string? model = Chunk("Source");
            if (positive is null || negative is null || seed is null || steps is null || cfg is null || sampler is null)
                issues.Add("Missing/invalid or conflicting literal; no default applied.");
            return new(format, issues.Count == 0 ? "recognized" : "partial",
                positive,negative,seed,steps,cfg,sampler,scheduler,model,null,width,height,
                fields,[],characters.AsReadOnly(),raw,issues.Distinct().ToArray());
        }
        catch(JsonException) { return Empty(format,"invalid",raw,"Malformed NovelAI JSON."); }
        catch(InvalidDataException e) { return Empty(format,"invalid",raw,e.Message); }
    }

    private static string? ReadCaption(JsonElement root,string key,string role,string? legacy,
        List<CharacterCaption> characters,List<string> issues,CancellationToken token)
    {
        var value = Get(root,key);
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return legacy;
        var caption = Get(value,"caption");
        if (caption.ValueKind != JsonValueKind.Object)
        { issues.Add("Unsupported structured caption: "+key); return null; }
        string? baseText = String(caption,"base_caption");
        if (baseText is null) issues.Add("Missing structured base caption: "+key);
        // Keep both representations in raw entries. Divergence may be legitimate; do not silently flatten.
        if (legacy is not null && baseText is not null && legacy != baseText)
            issues.Add("Legacy and structured base caption differ: "+key);
        var chars = Get(caption,"char_captions");
        if (chars.ValueKind != JsonValueKind.Array || chars.GetArrayLength() > MaxCharacters)
        { issues.Add("Unsupported character array: "+key); return baseText; }
        int index=0;
        foreach (var item in chars.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var text = String(item,"char_caption");
            if (text is null) issues.Add("Missing character caption: "+key);
            else characters.Add(new(role,index,text,item.GetRawText()));
            index++;
        }
        return baseText;
    }

    private static void CheckUnique(JsonElement element,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (element.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in element.EnumerateObject())
            {
                if (keys.Count >= MaxFields || !keys.Add(p.Name))
                    throw new InvalidDataException("Duplicate JSON key or object field limit.");
                CheckUnique(p.Value,token);
            }
        }
        else if(element.ValueKind==JsonValueKind.Array)
            foreach(var item in element.EnumerateArray()) CheckUnique(item,token);
    }

    private static string? Agree(string? a,string? b,string name,List<string> issues)
    { if(a is not null && b is not null && a!=b){issues.Add("Conflicting "+name);return null;}return a??b; }
    private static JsonElement Get(JsonElement obj,string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key,out var v)?v:default;
    private static string? String(JsonElement obj,string key) =>
        Get(obj,key) is {ValueKind:JsonValueKind.String} v?v.GetString():null;
    private static int? NumberInt(JsonElement obj,string key) =>
        Get(obj,key) is {ValueKind:JsonValueKind.Number} v && v.TryGetInt32(out int n) && n>0?n:null;
    private static ulong? U64(string? value) =>
        ulong.TryParse(value,NumberStyles.None,Invariant,out var n)?n:null;
    private static int? PositiveInt(string? value) =>
        int.TryParse(value,NumberStyles.None,Invariant,out var n)&&n>0?n:null;
    private static double? Finite(string? value) =>
        double.TryParse(value,NumberStyles.Float,Invariant,out var n)&&double.IsFinite(n)?n:null;
    private static (int? Width,int? Height) Size(string? value)
    {
        var parts=value?.Split('x');
        return parts is {Length:2}?(PositiveInt(parts[0]),PositiveInt(parts[1])):(null,null);
    }
    private static FlatMetadata Empty(string format,string status,PngTextEntry[] raw,string issue) =>
        new(format,status,null,null,null,null,null,null,null,null,null,null,null,[],[],[],raw,[issue]);
}
