using System.Globalization;
using System.Text;
using Lumine.Core.GenerationMetadata;
using Lumine.Library;

namespace Lumine.App;

// An editor draft is separate from the applied query. Only an explicit
// successful Apply may publish a snapshot; invalid input never means Clear.
internal sealed record GenerationSearchDraft(
    IReadOnlyList<IReadOnlyList<GenerationSearchTerm>> Groups,
    bool SameStage = true,
    bool IncludeUnassociated = false,
    MetadataFamily? Family = null,
    MetadataStatus? Status = null,
    GenerationSearchCoverage? Coverage = null)
{
    internal const int MaxGroups = 8;
    internal const int MaxTerms = 16;

    internal static GenerationSearchDraft FromApplied(
        GenerationSearchQuery? query,
        GenerationSearchCoverage? coverage) =>
        new(
            query is null
                ? Array.Empty<IReadOnlyList<GenerationSearchTerm>>()
                : Array.AsReadOnly(query.Alternatives.Select(group =>
                    (IReadOnlyList<GenerationSearchTerm>)Array.AsReadOnly(group.ToArray())).ToArray()),
            query?.SameStage ?? true,
            query?.IncludeUnassociated ?? false,
            query?.Family,
            query?.Status,
            coverage);

    internal bool TryBuild(out GenerationSearchSelection? selection, out string? error)
    {
        selection = null;
        error = null;
        if (Groups.Count > MaxGroups)
        {
            error = "条件グループは8個までです。";
            return false;
        }

        if ((Family is { } family && !Enum.IsDefined(family))
            || (Status is { } status && !Enum.IsDefined(status))
            || (Coverage is { } coverage && !Enum.IsDefined(coverage)))
        {
            error = "生成形式・解析結果・索引状態を選び直してください。";
            return false;
        }

        var groups = new List<IReadOnlyList<GenerationSearchTerm>>(Groups.Count);
        int termCount = 0;
        foreach (var group in Groups)
        {
            if (group.Count == 0 || group.Count > MaxTerms - termCount)
            {
                error = "各グループに条件を1件以上、全体で16件以内にしてください。";
                return false;
            }

            termCount += group.Count;
            var terms = new List<GenerationSearchTerm>(group.Count);
            foreach (var term in group)
            {
                if (!TryNormalize(term, out var normalized, out error))
                {
                    return false;
                }

                terms.Add(normalized!);
            }

            groups.Add(terms.AsReadOnly());
        }

        // Every typed predicate requires a current envelope. Combining it
        // with a non-current coverage is logically empty, never a NOT match.
        bool hasQuery = groups.Count > 0 || Family.HasValue || Status.HasValue;
        if (hasQuery && Coverage is { } selectedCoverage
            && selectedCoverage != GenerationSearchCoverage.Current)
        {
            error = "未処理などの索引状態を調べる場合は、生成条件・形式・解析結果を外してください。";
            return false;
        }

        var query = hasQuery
            ? new GenerationSearchQuery(groups.AsReadOnly(), SameStage,
                IncludeUnassociated, Family, Status)
            : null;
        selection = new GenerationSearchSelection(query, Coverage);
        return true;
    }

    private static bool TryNormalize(
        GenerationSearchTerm term,
        out GenerationSearchTerm? normalized,
        out string? error)
    {
        normalized = null;
        error = null;
        if (!Enum.IsDefined(term.Field) || !Enum.IsDefined(term.Match))
        {
            error = "検索項目と一致方法を選び直してください。";
            return false;
        }

        // Validate the original length (the repository does so too).
        // Never Trim, case-fold, or parse a literal as FTS syntax.
        if (string.IsNullOrWhiteSpace(term.Value) || term.Value.Length > 1024
            || term.Value.Contains('\0'))
        {
            error = "検索値は空白以外の1〜1024文字で入力してください。";
            return false;
        }

        if (term.Role is { } role
            && (term.Field is not (GenerationSearchField.Model or GenerationSearchField.Lora)
                || string.IsNullOrWhiteSpace(role) || role.Length > 128 || role.Contains('\0')))
        {
            error = "役割はModel・LoRAのみ、空白以外の128文字以内で指定できます。";
            return false;
        }

        if (term.Field == GenerationSearchField.Seed
            && (term.Match != GenerationSearchMatch.Exact
                || !ulong.TryParse(term.Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong seed)
                || seed.ToString(CultureInfo.InvariantCulture) != term.Value))
        {
            error = "Seedは完全一致で、0〜18446744073709551615の整数を先頭ゼロなしで入力してください。";
            return false;
        }

        try
        {
            var value = term.Value.Normalize(NormalizationForm.FormC);
            if (value.Length > 1024)
            {
                error = "正規化後の検索値が1024文字を超えています。";
                return false;
            }

            normalized = term with { Value = value };
            return true;
        }
        catch (ArgumentException)
        {
            error = "検索値に無効なUnicode文字が含まれています。";
            return false;
        }
    }
}

internal sealed record GenerationSearchSelection(
    GenerationSearchQuery? Query,
    GenerationSearchCoverage? Coverage)
{
    internal const string IndexedOnlyGuidance =
        "現在の索引に基づく結果です。解析待ち・索引作成待ちの画像は含まれません。索引状態で確認するか、フィルター内の「生成検索結果を更新」を使用してください。";

    internal bool IsActive => Query is not null || Coverage.HasValue;

    // Preserve all ordinary constraints, including the cursor sort contract.
    internal AssetQuery ApplyTo(AssetQuery ordinary) =>
        ordinary with { Generation = Query, GenerationCoverage = Coverage };

    // Record equality on IReadOnlyList is reference equality. Compare the
    // bounded values instead to avoid a new count/page on equivalent Apply.
    internal bool EquivalentTo(GenerationSearchSelection other)
    {
        if (Coverage != other.Coverage) return false;
        if (Query is null || other.Query is null) return Query is null && other.Query is null;
        if (Query.SameStage != other.Query.SameStage
            || Query.IncludeUnassociated != other.Query.IncludeUnassociated
            || Query.Family != other.Query.Family || Query.Status != other.Query.Status
            || Query.Alternatives.Count != other.Query.Alternatives.Count)
        {
            return false;
        }

        for (int i = 0; i < Query.Alternatives.Count; i++)
        {
            if (!Query.Alternatives[i].SequenceEqual(other.Query.Alternatives[i])) return false;
        }

        return true;
    }
}
