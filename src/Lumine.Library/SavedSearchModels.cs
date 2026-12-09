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
    LibraryMissing,
    AssetConflict,
    Unchanged
}

// The revision is the current revision only after a successful operation.
// A conflict never supplies another library's data or an implicit fallback.
public sealed record SavedSearchWriteResult(SavedSearchWriteStatus Status, long? Id = null, long? Revision = null)
{
    public SavedSearchDefinitionUndo? Undo { get; init; }
}

// One bounded capability from a committed rename or condition update.
// Previous payload is private to the repository; null means name-only Undo.
// It is not a public draft and cannot be synthesized by a product caller.
public sealed class SavedSearchDefinitionUndo
{
    internal SavedSearchDefinitionUndo(string databasePath,string catalogIdentity,long libraryId,long id,long revision,
        string previousName,string previousKey,byte[]? previousPayload)
    {
        DatabasePath=databasePath;
        CatalogIdentity=catalogIdentity;
        LibraryId=libraryId;
        SavedSearchId=id;
        Revision=revision;
        PreviousName=previousName;
        PreviousKey=previousKey;
        PreviousPayload=previousPayload;
    }

    public long LibraryId { get; }
    public long SavedSearchId { get; }
    public long Revision { get; }
    public string PreviousName { get; }
    internal string DatabasePath { get; }
    internal string CatalogIdentity { get; }
    internal string PreviousKey { get; }
    internal byte[]? PreviousPayload { get; }
}

public enum SavedSearchDisposition
{
    Automatic = 0,
    Include = 1,
    Exclude = 2
}

// An exception is tied to the observed source revision, not just its path.
public sealed record SavedSearchOverrideChange(long AssetId, long SourceRevision,
    SavedSearchDisposition Disposition);

public sealed record SavedSearchOverrideState(long AssetId, long SourceRevision,
    SavedSearchDisposition Disposition);

public sealed class SavedSearchOverrideUndo
{
    internal SavedSearchOverrideUndo(string databasePath,string catalogIdentity,long libraryId, long savedSearchId, long revision,
        IReadOnlyList<SavedSearchOverrideChange> previous)
    {
        DatabasePath=databasePath;
        CatalogIdentity=catalogIdentity;
        LibraryId = libraryId;
        SavedSearchId = savedSearchId;
        Revision = revision;
        Previous = previous;
    }

    public long LibraryId { get; }
    public long SavedSearchId { get; }
    public long Revision { get; }
    internal string DatabasePath { get; }
    internal string CatalogIdentity { get; }
    internal IReadOnlyList<SavedSearchOverrideChange> Previous { get; }
}

public sealed record SavedSearchOverrideResult(SavedSearchWriteStatus Status,
    long? Revision = null, SavedSearchOverrideUndo? Undo = null);

// A repository-issued immutable snapshot; the SQL statement also verifies
// that the definition still has this exact library/id/revision.
public sealed class SavedSearchScope
{
    internal SavedSearchScope(SavedSearchDefinition definition,string databasePath,string catalogIdentity,bool hasPhysicalOverrides)
    {
        DatabasePath=databasePath;
        CatalogIdentity=catalogIdentity;
        HasPhysicalOverrides=hasPhysicalOverrides;
        Summary = definition.Summary;
        Query = LibraryRepository.SnapshotSavedSearchQuery(definition.Query);
    }

    public SavedSearchSummary Summary { get; }
    public AssetQuery Query { get; }
    // Snapshot of physical rows, including obsolete source revisions.
    // The query statement rechecks revision, identity and absence.
    internal bool HasPhysicalOverrides { get; }
    internal string DatabasePath { get; }
    internal string CatalogIdentity { get; }
}
