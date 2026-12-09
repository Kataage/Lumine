using System.Text;
using System.Text.Json;

namespace Lumine.Core.GenerationMetadata;

public enum GenerationReuseKind { ComfyWorkflow, ComfyApiPrompt, ForgeParameters, PositivePrompt, NegativePrompt }
public enum GenerationReuseStatus { Ready, Missing, Ambiguous, Invalid, Unsupported, Stale }

// Payload is the extracted Unicode text, not the original container encoding.
// Never interpret JSON as executable instructions or reconstruct settings from projections.
public sealed record GenerationReusePayload(GenerationReuseKind Kind, string Text,
    SourceStamp Source, MetadataProvenance Origin, bool Partial);
public sealed record GenerationReuseResult(GenerationReuseStatus Status, GenerationReusePayload? Payload);

public static class GenerationReuseSelection
{
    // Match the existing per-entry reader ceiling. No larger clipboard/export payloads.
    public const int MaxUtf8Bytes = 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static GenerationReuseResult Select(MetadataDocument document, SourceStamp current,
        GenerationReuseKind kind, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(current);
        token.ThrowIfCancellationRequested();
        if (!document.IsCurrent(current, GenerationMetadataVersions.ParserVersion))
            return Fail(GenerationReuseStatus.Stale);
        if (document.Status == MetadataStatus.Ambiguous || document.Family == MetadataFamily.Mixed)
            return Fail(GenerationReuseStatus.Ambiguous);
        if (document.Status == MetadataStatus.Invalid)
            return Fail(GenerationReuseStatus.Invalid);
        if (kind is GenerationReuseKind.PositivePrompt or GenerationReuseKind.NegativePrompt)
            return SelectPrompt(document, current, kind, token);
        string key = kind switch
        {
            GenerationReuseKind.ComfyWorkflow => "workflow",
            GenerationReuseKind.ComfyApiPrompt => "prompt",
            GenerationReuseKind.ForgeParameters => "parameters",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        PngTextEntry? entry = null;
        foreach (var raw in document.RawText)
        {
            token.ThrowIfCancellationRequested();
            if (!string.Equals(raw.Keyword, key, StringComparison.Ordinal)) continue;
            if (entry is not null) return Fail(GenerationReuseStatus.Ambiguous);
            entry = raw;
        }
        if (entry is null) return Fail(GenerationReuseStatus.Missing);
        if (document.Family != (kind == GenerationReuseKind.ForgeParameters
                ? MetadataFamily.A1111Compatible : MetadataFamily.ComfyGraph))
            return Fail(GenerationReuseStatus.Unsupported);
        if (document.Status == MetadataStatus.Unsupported)
            return Fail(GenerationReuseStatus.Unsupported);
        try
        {
            if (string.IsNullOrWhiteSpace(entry.Text) || entry.Text.Contains('\0') ||
                entry.Text.Length > MaxUtf8Bytes || StrictUtf8.GetByteCount(entry.Text) > MaxUtf8Bytes)
                return Fail(GenerationReuseStatus.Invalid);
        }
        catch (EncoderFallbackException) { return Fail(GenerationReuseStatus.Invalid); }

        if (kind == GenerationReuseKind.ForgeParameters)
        {
            // Require recognized infotext syntax, even for incomplete typed settings.
            // Raw copy retains CRLF, whitespace, unknown settings and uint64 literals.
            if (document.Flat is not { Format: "a1111-compatible", Fields.Count: >= 3 } flat ||
                flat.Status is not ("recognized" or "partial") ||
                !flat.Fields.Any(f => f.Key == "Steps") ||
                !flat.Fields.Any(f => f.Key is "Sampler" or "Seed") ||
                flat.RawEntries.Count(e => e.Keyword == key) != 1 ||
                flat.RawEntries.Single(e => e.Keyword == key) != entry)
                return Fail(GenerationReuseStatus.Invalid);
        }
        else
        {
            try
            {
                using var json = JsonDocument.Parse(entry.Text, new JsonDocumentOptions { MaxDepth = 64 });
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !UniqueKeys(root, token))
                    return Fail(GenerationReuseStatus.Invalid);
                if (kind == GenerationReuseKind.ComfyWorkflow)
                {
                    if (!root.TryGetProperty("version", out var version) ||
                        version.ValueKind != JsonValueKind.Number || !version.TryGetDecimal(out var number))
                        return Fail(GenerationReuseStatus.Invalid);
                    if (number is not (0.4m or 1m)) return Fail(GenerationReuseStatus.Unsupported);
                    if (!root.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array ||
                        nodes.GetArrayLength() > 2048)
                        return Fail(GenerationReuseStatus.Invalid);
                    foreach (var node in nodes.EnumerateArray())
                    {
                        token.ThrowIfCancellationRequested();
                        if (node.ValueKind != JsonValueKind.Object ||
                            !node.TryGetProperty("id", out var id) ||
                            id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String) ||
                            !node.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
                            string.IsNullOrWhiteSpace(type.GetString()))
                            return Fail(GenerationReuseStatus.Invalid);
                    }
                }
                else
                {
                    // API format is not a UI workflow. Require actual API node shape and
                    // parser evidence; unknown custom classes remain opaque observations.
                    if (document.Graph is not { } graph ||
                        !string.Equals(graph.RawPrompt, entry.Text, StringComparison.Ordinal) ||
                        graph.Status is not ("recognized" or "partial"))
                        return Fail(GenerationReuseStatus.Invalid);
                    int count = 0;
                    foreach (var node in root.EnumerateObject())
                    {
                        token.ThrowIfCancellationRequested();
                        if (++count > 2048 || node.Name.Length is < 1 or > 128 ||
                            node.Value.ValueKind != JsonValueKind.Object ||
                            !node.Value.TryGetProperty("class_type", out var type) ||
                            type.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(type.GetString()) ||
                            !node.Value.TryGetProperty("inputs", out var inputs) ||
                            inputs.ValueKind != JsonValueKind.Object)
                            return Fail(GenerationReuseStatus.Invalid);
                    }
                    if (count == 0) return Fail(GenerationReuseStatus.Invalid);
                }
            }
            catch (JsonException) { return Fail(GenerationReuseStatus.Invalid); }
        }
        token.ThrowIfCancellationRequested();
        return new(GenerationReuseStatus.Ready, new(kind, entry.Text, current,
            new(document.Container, key, entry.ChunkOffset),
            document.Status != MetadataStatus.Recognized));
    }

    // Prompt extraction is a separate, explicitly labelled operation. Never
    // concatenate conditioning nodes, infer execution, or choose among stages.
    // Flat infotext prompts may have parser-normalized whitespace; unlike the
    // raw artifacts they are not advertised as byte-exact container text.
    private static GenerationReuseResult SelectPrompt(MetadataDocument document,
        SourceStamp current, GenerationReuseKind kind, CancellationToken token)
    {
        if (document.Family is not (MetadataFamily.ComfyGraph or MetadataFamily.A1111Compatible))
            return Fail(document.Status == MetadataStatus.Missing
                ? GenerationReuseStatus.Missing : GenerationReuseStatus.Unsupported);
        var parent = Select(document, current, document.Family == MetadataFamily.ComfyGraph
            ? GenerationReuseKind.ComfyApiPrompt : GenerationReuseKind.ForgeParameters, token);
        if (parent.Status != GenerationReuseStatus.Ready)
            return parent;
        string role = kind == GenerationReuseKind.PositivePrompt ? "positive" : "negative";
        GenerationStage? stage = null;
        foreach (var candidate in document.Stages)
        {
            token.ThrowIfCancellationRequested();
            // An unassociated sampler or a second stage is not a confirmed
            // prompt for the selected image. Refuse rather than guess.
            if (stage is not null || candidate.Scope == ProjectionScope.Unassociated)
                return Fail(GenerationReuseStatus.Ambiguous);
            stage = candidate;
        }
        if (stage is null) return Fail(GenerationReuseStatus.Missing);
        if (document.Family == MetadataFamily.ComfyGraph &&
            (document.Outputs.Count != 1 || document.Outputs[0].Partial ||
             document.Outputs[0].StageIds.Count != 1 ||
             document.Outputs[0].StageIds[0] != stage.Id))
            return Fail(GenerationReuseStatus.Ambiguous);
        PromptValue? prompt = null;
        foreach (var value in stage.Prompts)
        {
            token.ThrowIfCancellationRequested();
            if (value.Role != role || value.CharacterIndex is not null) continue;
            if (prompt is not null) return Fail(GenerationReuseStatus.Ambiguous);
            prompt = value;
        }
        if (prompt is null) return Fail(GenerationReuseStatus.Missing);
        if (prompt.Origin.Key != parent.Payload!.Origin.Key ||
            prompt.Origin.Container != parent.Payload.Origin.Container ||
            prompt.Origin.Offset != parent.Payload.Origin.Offset ||
            prompt.Origin.Role != role)
            return Fail(GenerationReuseStatus.Invalid);
        try
        {
            // An explicitly empty prompt is an observation, but not a useful
            // clipboard/export action. Do not copy a fabricated placeholder.
            if (string.IsNullOrWhiteSpace(prompt.Text)) return Fail(GenerationReuseStatus.Missing);
            if (prompt.Text.Contains('\0') || prompt.Text.Length > MaxUtf8Bytes ||
                StrictUtf8.GetByteCount(prompt.Text) > MaxUtf8Bytes)
                return Fail(GenerationReuseStatus.Invalid);
        }
        catch (EncoderFallbackException) { return Fail(GenerationReuseStatus.Invalid); }
        token.ThrowIfCancellationRequested();
        return new(GenerationReuseStatus.Ready, new(kind, prompt.Text, current,
            prompt.Origin, document.Status != MetadataStatus.Recognized || stage.Issues.Count != 0));
    }

    private static bool UniqueKeys(JsonElement element, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
                if (!names.Add(property.Name) || !UniqueKeys(property.Value, token)) return false;
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray())
                if (!UniqueKeys(item, token)) return false;
        return true;
    }

    private static GenerationReuseResult Fail(GenerationReuseStatus status) => new(status, null);
}
