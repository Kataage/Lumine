using System.Text;

namespace Lumine.Core.Tags;

// #841 dictionary lookup keys only. Never apply this normalization to
// existing user-owned tags or raw generation metadata.
public enum TagDictionaryTermKind
{
    Canonical,
    Alias,
    JapaneseLabel
}

public static class TagDictionaryKey
{
    public const int ContractVersion = 1;
    public const int MaxNameLength = 512;
    public const int MaxLabelLength = 1024;

    // Key generation is not canonical identity or alias resolution.
    // Keep source strings and provenance independently; even identical keys
    // can represent different source records. Japanese labels are candidates,
    // never an instruction to assign or rewrite a user's tag.
    public static bool TryCreate(string? source, TagDictionaryTermKind kind, out string key)
    {
        key = string.Empty;
        if (kind is not (TagDictionaryTermKind.Canonical or TagDictionaryTermKind.Alias or
            TagDictionaryTermKind.JapaneseLabel))
            return false;
        bool label = kind == TagDictionaryTermKind.JapaneseLabel;
        int limit = label ? MaxLabelLength : MaxNameLength;
        if (string.IsNullOrWhiteSpace(source) || source.Length > limit ||
            source.Any(IsForbidden))
            return false;

        try
        {
            // Danbooru's name convention uses lowercase and ASCII space to
            // underscore. Retain the original source spelling alongside the
            // derived key; NFC equivalence is only a lookup convenience.
            // Japanese labels get compatibility folding for width variants,
            // not underscore/space conversion or translation inference.
            string candidate = source.Normalize(label ? NormalizationForm.FormKC :
                NormalizationForm.FormC).Trim().ToLowerInvariant();
            if (!label)
                candidate = candidate.Replace(' ', '_');
            if (candidate.Length is < 1 || candidate.Length > limit ||
                candidate.Any(IsForbidden) || (!label && candidate.Any(char.IsWhiteSpace)))
                return false;
            key = candidate;
            return true;
        }
        catch (ArgumentException)
        {
            // Invalid UTF-16 must not turn into a replacement-character key.
            return false;
        }
    }

    private static bool IsForbidden(char value) =>
        char.IsControl(value) || value is '\u2028' or '\u2029';
}
