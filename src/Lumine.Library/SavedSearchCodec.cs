using System.Text;
using Lumine.Core.GenerationMetadata;

namespace Lumine.Library;

// Stable little-endian v1 binary payload; v2 adds a bounded assigned-tag suffix. No reflection, arbitrary object
// deserialization or SQL grammar. The reader bounds every allocation before
// reading and consumes exactly one complete payload. Unknown versions never
// become empty queries; v1 has no suffix and is still encoded byte-for-byte.
internal static class SavedSearchCodec
{
    internal const int MaxPayloadBytes = 256 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(AssetQuery query)
    {
        var q = LibraryRepository.SnapshotSavedSearchQuery(query);
        using var buffer = new MemoryStream();
        using var w = new BinaryWriter(buffer, Utf8, leaveOpen: true);
        w.Write(q.AssignedTags is null ? LibraryRepository.SavedSearchContractVersion : 2);
        Text(w, q.SearchText);
        if (q.RequiredTags is { } tags)
        {
            w.Write(tags.Count);
            foreach (var tag in tags) Text(w, tag);
        }
        else w.Write(-1);
        Number(w, q.MinRating);
        Number(w, q.MaxRating);
        Number(w, q.Favorite.HasValue ? (q.Favorite.Value ? 1 : 0) : null);
        Text(w, q.StatusLabel);
        Text(w, q.ColorLabel);
        w.Write((int)q.SortOrder);
        Text(w, q.FolderPathPrefix);
        Number(w, q.GenerationCoverage is { } coverage ? (int)coverage : null);
        Flag(w, q.Generation is not null);
        if (q.Generation is { } g)
        {
            Flag(w, g.SameStage);
            Flag(w, g.IncludeUnassociated);
            Number(w, g.Family is { } family ? (int)family : null);
            Number(w, g.Status is { } status ? (int)status : null);
            w.Write(g.Alternatives.Count);
            foreach (var group in g.Alternatives)
            {
                w.Write(group.Count);
                foreach (var term in group)
                {
                    w.Write((int)term.Field);
                    Text(w, term.Value);
                    w.Write((int)term.Match);
                    Text(w, term.Role);
                    Flag(w, term.Exclude);
                }
            }
        }
        if (q.AssignedTags is { } assigned)
        {
            w.Write(assigned.Alternatives.Count);
            foreach (var group in assigned.Alternatives)
            {
                w.Write(group.Count);
                foreach (var term in group)
                {
                    Text(w, term.Value);
                    w.Write((int)term.Match);
                    Flag(w, term.Exclude);
                }
            }
        }
        w.Flush();
        if (buffer.Length > MaxPayloadBytes)
            throw new ArgumentException("Saved search payload budget.", nameof(query));
        return buffer.ToArray();
    }

    internal static AssetQuery Decode(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length is < 4 or > MaxPayloadBytes)
            throw new InvalidDataException("Saved search payload size.");
        try
        {
            using var buffer = new MemoryStream(payload, writable: false);
            using var r = new BinaryReader(buffer, Utf8, leaveOpen: true);
            int version = r.ReadInt32();
            if (version is not (LibraryRepository.SavedSearchContractVersion or 2))
                throw new InvalidDataException("Unsupported saved search version.");
            string? search = Text(r, 256);
            int tagCount = Count(r, 128, allowNull: true);
            IReadOnlyList<string>? tags = null;
            if (tagCount >= 0)
            {
                var values = new List<string>(tagCount);
                for (int i = 0; i < tagCount; i++)
                    values.Add(Text(r, 128) ?? throw new InvalidDataException("Null saved tag."));
                tags = values.AsReadOnly();
            }
            int? min = Number(r), max = Number(r), favoriteNumber = Number(r);
            bool? favorite = favoriteNumber switch
            {
                null => null,
                0 => false,
                1 => true,
                _ => throw new InvalidDataException("Invalid saved favorite flag.")
            };
            string? statusLabel = Text(r, 64), color = Text(r, 64);
            var sort = (AssetSortOrder)r.ReadInt32();
            string? folder = Text(r, LibraryRepository.SavedSearchMaxFolderPathLength);
            var coverage = Number(r);
            GenerationSearchQuery? generation = null;
            if (Flag(r))
            {
                bool sameStage = Flag(r), unassociated = Flag(r);
                int? family = Number(r), status = Number(r);
                int groups = Count(r, 8);
                var alternatives = new List<IReadOnlyList<GenerationSearchTerm>>(groups);
                int total = 0;
                for (int g = 0; g < groups; g++)
                {
                    int terms = Count(r, 16 - total);
                    if (terms == 0) throw new InvalidDataException("Empty saved search group.");
                    total += terms;
                    var group = new List<GenerationSearchTerm>(terms);
                    for (int t = 0; t < terms; t++)
                    {
                        var field = (GenerationSearchField)r.ReadInt32();
                        string value = Text(r, 1024) ?? throw new InvalidDataException("Null saved search value.");
                        var match = (GenerationSearchMatch)r.ReadInt32();
                        string? role = Text(r, 128);
                        group.Add(new GenerationSearchTerm(field, value, match, role, Flag(r)));
                    }
                    alternatives.Add(group.AsReadOnly());
                }
                generation = new GenerationSearchQuery(alternatives.AsReadOnly(), sameStage, unassociated,
                    family.HasValue ? (MetadataFamily)family.Value : null,
                    status.HasValue ? (MetadataStatus)status.Value : null);
            }
            AssignedTagQuery? assigned = null;
            if (version == 2)
            {
                int groups = Count(r, AssignedTagQuery.MaxGroups);
                if (groups == 0) throw new InvalidDataException("Empty assigned-tag query.");
                int total = 0;
                var alternatives = new List<IReadOnlyList<AssignedTagTerm>>(groups);
                for (int g = 0; g < groups; g++)
                {
                    int terms = Count(r, AssignedTagQuery.MaxTerms - total);
                    if (terms == 0) throw new InvalidDataException("Empty assigned-tag group.");
                    total += terms;
                    var group = new List<AssignedTagTerm>(terms);
                    for (int j = 0; j < terms; j++)
                        group.Add(new(Text(r, 128) ?? throw new InvalidDataException("Null assigned-tag value."),
                            (AssignedTagMatch)r.ReadInt32(), Flag(r)));
                    alternatives.Add(group.AsReadOnly());
                }
                assigned = new(alternatives.AsReadOnly());
            }
            if (buffer.Position != buffer.Length)
                throw new InvalidDataException("Trailing saved search data.");
            return LibraryRepository.SnapshotSavedSearchQuery(new AssetQuery(search, tags, min, max,
                favorite, statusLabel, color, sort, folder)
            {
                Generation = generation,
                AssignedTags = assigned,
                GenerationCoverage = coverage.HasValue ? (GenerationSearchCoverage)coverage.Value : null
            });
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated saved search payload.", ex);
        }
        catch (ArgumentException ex)
        {
            throw new InvalidDataException("Invalid saved search payload.", ex);
        }
    }

    private static void Flag(BinaryWriter w, bool value) => w.Write((byte)(value ? 1 : 0));

    private static bool Flag(BinaryReader r) => r.ReadByte() switch
    {
        0 => false,
        1 => true,
        _ => throw new InvalidDataException("Invalid saved search flag.")
    };

    private static void Number(BinaryWriter w, int? value)
    {
        Flag(w, value.HasValue);
        if (value.HasValue) w.Write(value.Value);
    }

    private static int? Number(BinaryReader r) => Flag(r) ? r.ReadInt32() : null;

    private static int Count(BinaryReader r, int maximum, bool allowNull = false)
    {
        int count = r.ReadInt32();
        if (count < (allowNull ? -1 : 0) || count > maximum)
            throw new InvalidDataException("Saved search collection budget.");
        return count;
    }

    private static void Text(BinaryWriter w, string? value)
    {
        if (value is null) { w.Write(-1); return; }
        byte[] bytes = Utf8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
    }

    private static string? Text(BinaryReader r, int maxChars)
    {
        int count = Count(r, checked(maxChars * 4), allowNull: true);
        if (count == -1) return null;
        if (count > r.BaseStream.Length - r.BaseStream.Position)
            throw new InvalidDataException("Truncated saved search string.");
        var bytes = r.ReadBytes(count);
        if (bytes.Length != count) throw new InvalidDataException("Truncated saved search string.");
        string result = Utf8.GetString(bytes);
        if (result.Length > maxChars) throw new InvalidDataException("Saved search string budget.");
        return result;
    }
}
