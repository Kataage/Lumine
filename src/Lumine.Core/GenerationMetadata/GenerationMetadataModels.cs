namespace Lumine.Core.GenerationMetadata;

// Parsed declarations are observations, not proof of actual generator execution.
// Consumers must validate source/version and retain scope/provenance when persisting.
// Ordered extracted metadata text; this does not assert pixel validity.
public sealed record PngTextEntry(
    string Keyword, string Text, string ChunkType, long ChunkOffset,
    bool AfterImageData, string Language, string TranslatedKeyword);

// Generation graph evidence. Values are observed literals, not proof of executed nodes.
public sealed record GraphText(string NodeId, string Text);
public sealed record GraphModel(string NodeId, string Name, string Role);
public sealed record GraphLora(string NodeId, string Name, string Role, double? Strength);
// Directly linked empty-latent declaration, NOT the final output pixel dimensions.
public sealed record GraphLatentSize(string NodeId,int Width,int Height);
public sealed record GraphStage(
    string NodeId, string ClassType, ulong? Seed, string? AddNoise, int? Steps,
    double? Cfg, string? Sampler, string? Scheduler, double? Denoise,
    int? StartAtStep, int? EndAtStep, string? ReturnWithLeftoverNoise,
    IReadOnlyList<GraphText> Positive, IReadOnlyList<GraphText> Negative,
    IReadOnlyList<GraphModel> Models, IReadOnlyList<GraphLora> Loras,
    IReadOnlyList<string> Issues, GraphLatentSize? DeclaredLatentSize = null);
public sealed record GraphOutput(string NodeId, IReadOnlyList<string> StageIds, bool Partial);
public sealed record GraphResult(
    string Status, string? RawPrompt, IReadOnlyList<string> RawWorkflows,
    IReadOnlyList<GraphStage> Stages, IReadOnlyList<GraphOutput> Outputs,
    IReadOnlyList<string> Issues);

// Selected EXIF evidence, not a full EXIF or image dump.
public sealed record ExifRawField(ushort Tag, ushort Type, string Ifd, long Offset, byte[] Bytes);

// Flat generation evidence. "recognized" describes the supported format, not proof of actual execution.
public sealed record InfotextField(string Key, string Value);
public sealed record DeclaredLora(string Origin, string Name, IReadOnlyList<string> Arguments, string Raw);
public sealed record CharacterCaption(string Role, int Index, string Text, string RawJson);
public sealed record FlatMetadata(
    string Format, string Status, string? Positive, string? Negative,
    ulong? Seed, int? Steps, double? Cfg, string? Sampler, string? Scheduler,
    string? Model, string? ModelHash, int? Width, int? Height,
    IReadOnlyList<InfotextField> Fields, IReadOnlyList<DeclaredLora> Loras,
    IReadOnlyList<CharacterCaption> Characters, IReadOnlyList<PngTextEntry> RawEntries,
    IReadOnlyList<string> Issues);

public static class GenerationMetadataVersions
{
    public const int ContractVersion=1;
    public const int ParserVersion=1;
}

// Versioned parser -> Library contract. No Image, DB or UI dependency.
public enum MetadataStatus { Missing, Recognized, Partial, Ambiguous, Invalid, Unsupported }
public enum MetadataFamily { Unknown, ComfyGraph, A1111Compatible, NovelAi, Mixed }
public enum ProjectionScope { OutputCandidate, StageCandidate, DeclaredFlat, Unassociated }
public sealed record SourceStamp(long LibraryId,long AssetId,long Revision,long Size,long ModifiedUtcTicks,string? Identity);
public sealed record MetadataProvenance(string Container,string Key,long Offset,string? NodeId=null,string? Role=null);
public sealed record PromptValue(string Role,string Text,MetadataProvenance Origin,int? CharacterIndex=null);
public sealed record ModelValue(string Name,string Role,string? Hash,MetadataProvenance Origin);
public sealed record LoraValue(string Name,string Role,double? Strength,IReadOnlyList<string> DeclaredArguments,MetadataProvenance Origin);
public sealed record GenerationStage(
    string Id,ProjectionScope Scope,string? SeedDecimal,int? Steps,double? Cfg,string? Sampler,string? Scheduler,
    int? Width,int? Height,IReadOnlyList<PromptValue> Prompts,IReadOnlyList<ModelValue> Models,
    IReadOnlyList<LoraValue> Loras,IReadOnlyList<string> Issues);
public sealed record MetadataDocument(
    int ContractVersion,int ParserVersion,SourceStamp Source,string Container,MetadataFamily Family,MetadataStatus Status,
    IReadOnlyList<PngTextEntry> RawText,IReadOnlyList<ExifRawField> RawExif,IReadOnlyList<GenerationStage> Stages,
    IReadOnlyList<GraphOutput> Outputs,IReadOnlyList<string> Issues,GraphResult? Graph,FlatMetadata? Flat)
{
    // Reject stale/deleted/replaced assets and old parser results, even if a job finished late.
    public bool IsCurrent(SourceStamp current,int parserVersion) =>
        Source==current && ParserVersion==parserVersion && ContractVersion==GenerationMetadataVersions.ContractVersion;
}

// Explicit outcomes: only Ready carries a parsed document; failures are not successful absence.
public enum MetadataReadOutcome { Ready, SourceChanged, IdentityUnavailable, IoFailure, Invalid, UnsupportedContainer }
public sealed record SourceReadResult(MetadataReadOutcome Outcome, MetadataDocument? Document,
    long MetadataBytesRead, string? Detail);
