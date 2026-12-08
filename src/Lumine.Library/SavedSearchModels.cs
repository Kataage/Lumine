namespace Lumine.Library;

public sealed record SavedSearchSummary(long Id, long LibraryId, string Name, long Revision,
    DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);

public sealed record SavedSearchDefinition(SavedSearchSummary Summary, AssetQuery Query);

public enum SavedSearchWriteStatus
{
    Applied,
    Conflict,
    NameConflict,
    LimitReached,
    LibraryMissing
}

// The revision is the current revision only after a successful operation.
// A conflict never supplies another library's data or an implicit fallback.
public sealed record SavedSearchWriteResult(SavedSearchWriteStatus Status, long? Id = null, long? Revision = null);
