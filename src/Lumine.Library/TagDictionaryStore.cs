using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lumine.Core.Tags;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Lumine.Library;

public enum TagDictionaryMatch { Exact, Prefix, Contains }

// Source/Revision/Notice are supplied by the importer, not verified claims.
public sealed record TagDictionarySource(string Name, string Revision, string Notice);
public sealed record TagDictionarySnapshot(string Id, TagDictionarySource Source,
    string Sha256, int TagCount, int TermCount, int ReportedAliasConflictCount,
    int DuplicateRowCount = 0, int FormatVersion = 3);
// A prepared snapshot is not the active dictionary. Activation is an
// explicit compare-and-publish operation against the reviewed snapshot.
public sealed record TagDictionaryPreview(TagDictionarySnapshot Snapshot, string? BaseId);
public sealed record TagDictionaryState(TagDictionarySnapshot? Active, TagDictionarySnapshot? Previous,
    TagDictionaryPreview? Pending);
public sealed record TagDictionaryHit(string CanonicalName, string CanonicalKey, int Category,
    long PostCount, TagDictionaryTermKind Kind, string RawTerm,
    string? JapaneseLabel = null, IReadOnlyList<string>? ReportedAliases = null, int ReportedAliasCount = 0);
public sealed record TagDictionaryLookup(TagDictionarySnapshot? Snapshot,
    IReadOnlyList<TagDictionaryHit> Hits, bool Truncated);

// Explicit action only. Root must be the application's private data directory,
// not a library/image folder or an untrusted prebuilt database. No startup
// IO, no network, no asset catalog or user tag writes. SQLite is opened
// without pooling so a closed snapshot can be deleted on Windows.
public sealed class TagDictionaryStore
{
    public const long MaxInputBytes = 64L * 1024 * 1024;
    public const int MaxTags = 500000, MaxTerms = 2000000, MaxAliasesPerTag = 128, MaxHits = 64;
    private const int SnapshotVersion = 3;
    public const int MaxDisplayedAliases = 8;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string _root;
    private string Pointer => Path.Combine(_root, "active.txt");
    private string PendingPointer => Path.Combine(_root, "pending.txt");
    // Internal deterministic cancellation/concurrency barrier, never used by UI.
    internal Action<int>? ImportProgressForSmoke { get; set; }
    internal Action? BeforeActivationForSmoke { get; set; }
    private string LockPath => Path.Combine(_root, "dictionary.lock");

    public TagDictionaryStore(string privateRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(privateRoot);
        _root = Path.GetFullPath(privateRoot);
    }

    public Task<TagDictionaryPreview> PrepareCsvAsync(string csvPath, TagDictionarySource source,
        CancellationToken token = default) => Task.Run(() => Prepare(csvPath, source, token), token);
    public Task<TagDictionaryState> GetStateAsync(CancellationToken token = default) =>
        Task.Run(() => GetState(token), token);
    // UI review cannot silently replace a pending snapshot from another window/process.
    public Task<TagDictionaryPreview> PrepareNewCsvAsync(string csvPath, TagDictionarySource source,
        TagDictionaryState expected, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return Task.Run(() => Prepare(csvPath, source, token, expected), token);
    }
    public Task<TagDictionaryPreview?> GetPendingPreviewAsync(CancellationToken token = default) =>
        Task.Run(() => GetPendingPreview(token), token);
    public Task<TagDictionarySnapshot> ActivateAsync(TagDictionaryPreview preview, CancellationToken token = default) =>
        Task.Run(() => Activate(preview, token), token);
    public Task DiscardAsync(TagDictionaryPreview preview, CancellationToken token = default) =>
        Task.Run(() => Discard(preview, token), token);
    public Task<TagDictionaryLookup> LookupAsync(string input, TagDictionaryMatch match,
        CancellationToken token = default) => Task.Run(() => Lookup(input, match, token), token);
    public Task<TagDictionarySnapshot?> RollbackAsync(CancellationToken token = default) =>
        Task.Run(() => Rollback(token), token);
    public Task<TagDictionarySnapshot?> RollbackReviewedAsync(TagDictionaryState expected,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return Task.Run(() => Rollback(token, expected), token);
    }

    // Nonqueued exclusive operation across instances/processes. Busy surfaces
    // as IOException; callers must offer retry, not block the UI. No external
    // writes to the app-owned directory are supported.
    private FileStream Acquire() => new(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    private string Db(string id) => Path.Combine(_root, "snapshot-" + id + ".db");
    // A canonical N-format GUID contains exactly 32 lowercase ASCII hex digits.
    private static bool ValidId(string id)
    {
        if (id.Length != 32) return false;
        foreach (char c in id)
            if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) return false;
        return true;
    }
    private static (string? Current, string? Previous) ReadPointer(string pointer)
    {
        if (!File.Exists(pointer)) return (null, null);
        using var stream = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 32 or > 65) throw new InvalidDataException("Invalid dictionary pointer.");
        using var reader = new StreamReader(stream, Utf8, false);
        string[] ids = reader.ReadToEnd().Split('\n');
        if (ids.Length is < 1 or > 2 || !ids.All(ValidId) ||
            (ids.Length == 2 && ids[0] == ids[1]))
            throw new InvalidDataException("Invalid dictionary pointer.");
        return (ids[0], ids.Length == 2 ? ids[1] : null);
    }

    private void PublishPointer(string pointer, string current, string? previous, CancellationToken token)
    {
        string temp = Path.Combine(_root, "pointer-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Utf8.GetBytes(previous is null ? current : current + "\n" + previous);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            if (File.Exists(pointer)) File.Replace(temp, pointer, null);
            else File.Move(temp, pointer, overwrite: false);
            // Once publication commits, do not report cancellation/failure.
        }
        finally { TryDelete(temp); }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private void CollectObsolete(string? current, string? previous, string? pending = null)
    {
        // Only our private snapshot naming convention, under the exclusive lock.
        // Crash leftovers are harmless and removed at the next successful publish.
        try
        {
            foreach (string path in Directory.EnumerateFiles(_root, "snapshot-*.db"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                string id = name["snapshot-".Length..];
                if (ValidId(id) && id != current && id != previous && id != pending)
                    TryDelete(path);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var c = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "PRAGMA cache_size=-4096; PRAGMA temp_store=FILE; PRAGMA trusted_schema=OFF;";
            cmd.ExecuteNonQuery();
            return c;
        }
        catch { c.Dispose(); throw; }
    }

    private static void ValidateSource(TagDictionarySource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (value, limit) in new[] { (source.Name, 256), (source.Revision, 256), (source.Notice, 2048) })
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > limit || value.Any(char.IsControl))
                throw new ArgumentException("Invalid dictionary source description.");
            _ = Utf8.GetByteCount(value);
        }
    }

    private static string Key(string value, TagDictionaryTermKind kind) =>
        TagDictionaryKey.TryCreate(value, kind, out var key) ? key :
            throw new InvalidDataException("Invalid dictionary term.");

    private TagDictionaryPreview Prepare(string csvPath, TagDictionarySource source, CancellationToken token,
        TagDictionaryState? expected = null)
    {
        ValidateSource(source);
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(_root);
        using var lease = Acquire();
        var old = ReadPointer(Pointer);
        if (expected is not null && (expected.Pending is not null || ReadState() != expected))
            throw new InvalidOperationException("Dictionary state changed. Refresh before preparing.");
        using var input = new FileStream(csvPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > MaxInputBytes) throw new InvalidDataException("Dictionary file budget.");
        // Hash exactly the bytes from the same held read-only file handle.
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long readTotal = 0;
        int n;
        while ((n = input.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            readTotal += n;
            if (readTotal > MaxInputBytes) throw new InvalidDataException("Dictionary file budget.");
            hash.AppendData(buffer, 0, n);
        }
        string sha = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        input.Position = 0;
        int b1 = input.ReadByte(), b2 = input.ReadByte(), b3 = input.ReadByte();
        input.Position = b1 == 0xef && b2 == 0xbb && b3 == 0xbf ? 3 : 0;
        using var reader = new StreamReader(input, Utf8, detectEncodingFromByteOrderMarks: false);
        string id = Guid.NewGuid().ToString("N"), path = Db(id);
        bool published = false;
        try
        {
            int rows = 0, tags = 0, terms = 0, conflicts, duplicates = 0;
            using (var c = Open(path, SqliteOpenMode.ReadWriteCreate))
            {
                using (var schema = c.CreateCommand())
                {
                    schema.CommandText = """
                        PRAGMA journal_mode=DELETE;
                        PRAGMA synchronous=FULL;
                        PRAGMA foreign_keys=ON;
                        PRAGMA user_version=3;
                        CREATE TABLE snapshot(id TEXT NOT NULL, source TEXT NOT NULL, revision TEXT NOT NULL,
                            notice TEXT NOT NULL, sha TEXT NOT NULL, tags INTEGER NOT NULL,
                            terms INTEGER NOT NULL, conflicts INTEGER NOT NULL, duplicates INTEGER NOT NULL);
                        CREATE TABLE tag(id INTEGER PRIMARY KEY, raw TEXT NOT NULL,
                            key TEXT NOT NULL UNIQUE, category INTEGER NOT NULL, post_count INTEGER NOT NULL,
                            source_numbers TEXT NOT NULL, aliases TEXT NOT NULL, label TEXT NOT NULL);
                        CREATE TABLE term(id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, key TEXT NOT NULL,
                            tag_id INTEGER NOT NULL REFERENCES tag(id), raw TEXT NOT NULL,
                            UNIQUE(kind,key,tag_id,raw));
                        CREATE VIRTUAL TABLE term_fts USING fts5(key,content='',
                            tokenize='trigram case_sensitive 1',detail='none');
                        """;
                    schema.ExecuteNonQuery();
                }
                using var tx = c.BeginTransaction();
                using var tag = c.CreateCommand();
                tag.Transaction = tx;
                tag.CommandText = "INSERT INTO tag VALUES($id,$raw,$key,$category,$count,$numbers,$aliases,$label) ON CONFLICT(key) DO NOTHING";
                foreach (string parameter in new[] { "$id", "$raw", "$key", "$category", "$count", "$numbers", "$aliases", "$label" })
                    tag.Parameters.AddWithValue(parameter, 0);
                tag.Prepare();
                using var same = c.CreateCommand();
                same.Transaction = tx;
                // Compare all five decoded source fields, never merge conflicting evidence.
                same.CommandText = "SELECT 1 FROM tag WHERE key=$key AND raw=$raw AND source_numbers=$numbers AND aliases=$aliases AND label=$label";
                foreach (string parameter in new[] { "$key", "$raw", "$numbers", "$aliases", "$label" })
                    same.Parameters.AddWithValue(parameter, "");
                same.Prepare();
                using var term = c.CreateCommand();
                term.Transaction = tx;
                term.CommandText = "INSERT INTO term(kind,key,tag_id,raw) VALUES($kind,$key,$id,$raw)";
                foreach (string parameter in new[] { "$kind", "$key", "$id", "$raw" })
                    term.Parameters.AddWithValue(parameter, 0);
                term.Prepare();
                void AddTerm(string rawTerm, TagDictionaryTermKind kind)
                {
                    if (++terms > MaxTerms) throw new InvalidDataException("Dictionary term budget.");
                    term.Parameters["$kind"].Value = (int)kind;
                    term.Parameters["$key"].Value = Key(rawTerm, kind);
                    term.Parameters["$id"].Value = tags;
                    term.Parameters["$raw"].Value = rawTerm;
                    term.ExecuteNonQuery();
                }
                while (TagDictionaryCsv.ReadRow(reader, token) is { } fields)
                {
                    token.ThrowIfCancellationRequested();
                    if (++rows > MaxTags) throw new InvalidDataException("Dictionary row budget.");
                    if (!int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out int category) ||
                        category is not (0 or 1 or 3 or 4 or 5) ||
                        !long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out long count))
                        throw new InvalidDataException("Invalid category/count.");
                    tag.Parameters["$id"].Value = tags + 1;
                    tag.Parameters["$raw"].Value = fields[0];
                    tag.Parameters["$key"].Value = Key(fields[0], TagDictionaryTermKind.Canonical);
                    tag.Parameters["$category"].Value = category;
                    tag.Parameters["$count"].Value = count;
                    tag.Parameters["$numbers"].Value = fields[1] + ":" + fields[2];
                    tag.Parameters["$aliases"].Value = fields[3];
                    tag.Parameters["$label"].Value = fields[4];
                    if (tag.ExecuteNonQuery() == 0)
                    {
                        foreach (string parameter in new[] { "$key", "$raw", "$numbers", "$aliases", "$label" })
                            same.Parameters[parameter].Value = tag.Parameters[parameter].Value;
                        if (same.ExecuteScalar() is null)
                            throw new InvalidDataException("Conflicting canonical dictionary record.");
                        duplicates++;
                        continue;
                    }
                    tags++;
                    AddTerm(fields[0], TagDictionaryTermKind.Canonical);
                    if (fields[3].Length != 0)
                    {
                        string[] aliases = fields[3].Split(',');
                        if (aliases.Length > MaxAliasesPerTag) throw new InvalidDataException("Alias budget.");
                        foreach (var alias in aliases) AddTerm(alias, TagDictionaryTermKind.Alias);
                    }
                    if (fields[4].Length != 0) AddTerm(fields[4], TagDictionaryTermKind.JapaneseLabel);
                    ImportProgressForSmoke?.Invoke(tags);
                    token.ThrowIfCancellationRequested();
                }
                if (tags == 0) throw new InvalidDataException("Empty dictionary.");
                // CSV has no per-edge status/provenance. Every alias is reported,
                // never authoritative; preserve contradictory/cyclic candidates
                // without following edges. Count conflicting lookup keys.
                using var conflict = c.CreateCommand();
                conflict.Transaction = tx;
                // Count conflicts across the union of canonical and reported alias IDs.
                conflict.CommandText = """
                    SELECT count(*) FROM (
                      SELECT key FROM term WHERE kind IN (0,1)
                      GROUP BY key HAVING count(DISTINCT tag_id)>1
                    )
                    """;
                var handle = c.Handle ?? throw new InvalidOperationException("Dictionary connection closed.");
                using (token.UnsafeRegister(static state => raw.sqlite3_interrupt((sqlite3)state!), handle))
                {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        using var index = c.CreateCommand();
                        index.Transaction = tx;
                        // Immutable snapshot: build contentless candidate index
                        // once, before publishing. Raw terms stay in term.
                        index.CommandText = "INSERT INTO term_fts(rowid,key) SELECT id,key FROM term";
                        index.ExecuteNonQuery();
                        token.ThrowIfCancellationRequested();
                        conflicts = Convert.ToInt32(conflict.ExecuteScalar(), CultureInfo.InvariantCulture);
                    }
                    catch (SqliteException) when (token.IsCancellationRequested)
                    { throw new OperationCanceledException(token); }
                }
                token.ThrowIfCancellationRequested();
                using var meta = c.CreateCommand();
                meta.Transaction = tx;
                meta.CommandText = "INSERT INTO snapshot VALUES($id,$source,$revision,$notice,$sha,$tags,$terms,$conflicts,$duplicates)";
                meta.Parameters.AddWithValue("$id", id);
                meta.Parameters.AddWithValue("$source", source.Name);
                meta.Parameters.AddWithValue("$revision", source.Revision);
                meta.Parameters.AddWithValue("$notice", source.Notice);
                meta.Parameters.AddWithValue("$sha", sha);
                meta.Parameters.AddWithValue("$tags", tags);
                meta.Parameters.AddWithValue("$terms", terms);
                meta.Parameters.AddWithValue("$conflicts", conflicts);
                meta.Parameters.AddWithValue("$duplicates", duplicates);
                meta.ExecuteNonQuery();
                token.ThrowIfCancellationRequested();
                tx.Commit();
            }
            var snapshot = new TagDictionarySnapshot(id, source, sha, tags, terms, conflicts, duplicates, SnapshotVersion);
            // Build and commit a complete candidate, but never activate it
            // here. One durable pending slot allows review after restart.
            PublishPointer(PendingPointer, id, old.Current, token);
            published = true;
            CollectObsolete(old.Current, old.Previous, id);
            return new(snapshot, old.Current);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new InvalidDataException("Duplicate or invalid dictionary record.", ex);
        }
        finally
        {
            if (!published)
            {
                TryDelete(path);
                TryDelete(path + "-journal");
            }
        }
    }

    private static TagDictionarySnapshot ReadSnapshot(SqliteConnection c, string id)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        int version = Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        if (version is not (2 or SnapshotVersion))
            throw new InvalidDataException("Unsupported dictionary snapshot.");
        // v2 remains searchable/reviewable; details arrive on explicit reimport.
        cmd.CommandText = version == 2 ?
            "SELECT id,source,revision,notice,sha,tags,terms,conflicts,0 FROM snapshot LIMIT 2" :
            "SELECT id,source,revision,notice,sha,tags,terms,conflicts,duplicates FROM snapshot LIMIT 2";
        using var r = cmd.ExecuteReader();
        if (!r.Read() || r.GetString(0) != id) throw new InvalidDataException("Invalid dictionary identity.");
        var snapshot = new TagDictionarySnapshot(id, new(r.GetString(1), r.GetString(2), r.GetString(3)),
            r.GetString(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), version);
        if (r.Read() || snapshot.TagCount is < 1 or > MaxTags ||
            snapshot.TermCount < snapshot.TagCount || snapshot.TermCount > MaxTerms ||
            snapshot.ReportedAliasConflictCount < 0 || snapshot.DuplicateRowCount < 0 ||
            snapshot.DuplicateRowCount > MaxTags - snapshot.TagCount)
            throw new InvalidDataException("Invalid dictionary metadata.");
        return snapshot;
    }

    private TagDictionaryPreview? ReadPending()
    {
        var pending = ReadPointer(PendingPointer);
        if (pending.Current is not { } id) return null;
        var active = ReadPointer(Pointer);
        // An interrupted post-activation cleanup may leave a pending marker
        // for an already active/previous snapshot. Never expose it as a new
        // review or delete a committed snapshot on discard.
        if (id == active.Current || id == active.Previous) return null;
        using var c = Open(Db(id), SqliteOpenMode.ReadOnly);
        return new(ReadSnapshot(c, id), pending.Previous);
    }

    private TagDictionaryState ReadState()
    {
        var active = ReadPointer(Pointer);
        TagDictionarySnapshot? Snapshot(string? id)
        {
            if (id is null) return null;
            using var c = Open(Db(id), SqliteOpenMode.ReadOnly);
            return ReadSnapshot(c, id);
        }
        return new(Snapshot(active.Current), Snapshot(active.Previous), ReadPending());
    }

    private TagDictionaryState GetState(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root)) return new(null, null, null);
        using var lease = Acquire();
        var state = ReadState();
        token.ThrowIfCancellationRequested();
        return state;
    }

    private TagDictionaryPreview? GetPendingPreview(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root)) return null;
        using var lease = Acquire();
        var preview = ReadPending();
        token.ThrowIfCancellationRequested();
        return preview;
    }

    private TagDictionaryPreview RequirePending(TagDictionaryPreview expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var actual = ReadPending();
        if (actual is null || actual != expected)
            throw new InvalidOperationException("Dictionary preview is no longer current.");
        return actual;
    }

    private TagDictionarySnapshot Activate(TagDictionaryPreview expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root)) throw new InvalidOperationException("Dictionary preview missing.");
        using var lease = Acquire();
        var preview = RequirePending(expected);
        var old = ReadPointer(Pointer);
        if (old.Current != preview.BaseId)
            throw new InvalidOperationException("Active dictionary changed after preview.");
        BeforeActivationForSmoke?.Invoke();
        // Cancellation must still leave the staged snapshot available to
        // review/retry; after pointer publication the operation has committed.
        PublishPointer(Pointer, preview.Snapshot.Id, old.Current, token);
        TryDelete(PendingPointer);
        CollectObsolete(preview.Snapshot.Id, old.Current);
        return preview.Snapshot;
    }

    private void Discard(TagDictionaryPreview expected, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(expected);
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root)) throw new InvalidOperationException("Dictionary preview missing.");
        using var lease = Acquire();
        _ = RequirePending(expected);
        var active = ReadPointer(Pointer);
        token.ThrowIfCancellationRequested();
        File.Delete(PendingPointer);
        CollectObsolete(active.Current, active.Previous);
    }

    private TagDictionarySnapshot? Rollback(CancellationToken token, TagDictionaryState? expected = null)
    {
        token.ThrowIfCancellationRequested();
        if (!Directory.Exists(_root)) return null;
        using var lease = Acquire();
        var old = ReadPointer(Pointer);
        if (expected is not null && (expected.Pending is not null || ReadState() != expected))
            throw new InvalidOperationException("Dictionary state changed. Refresh before rollback.");
        if (old.Previous is not { } previous) return null;
        TagDictionarySnapshot snapshot;
        using (var c = Open(Db(previous), SqliteOpenMode.ReadOnly))
            snapshot = ReadSnapshot(c, previous);
        PublishPointer(Pointer, previous, old.Current, token);
        return snapshot;
    }

    // Exclusive Unicode scalar successor, not prefix + max char. SQLite
    // BINARY UTF8 ordering follows scalar order for valid Unicode strings.
    private static string? PrefixEnd(string key)
    {
        for (int i = key.Length - 1; i >= 0; i--)
        {
            if (char.IsLowSurrogate(key[i])) i--;
            int scalar = char.ConvertToUtf32(key, i);
            if (scalar == 0x10ffff) continue;
            int next = scalar + 1;
            if (next == 0xd800) next = 0xe000;
            return key[..i] + char.ConvertFromUtf32(next);
        }
        return null;
    }

    // Each quoted token contains exactly three Unicode scalars (not UTF-16
    // units). detail=none cannot accept longer phrases. A bounded subset of
    // necessary trigrams is sufficient: the literal instr recheck is mandatory.
    private static string? ContainsCandidateQuery(string key)
    {
        var scalars = new List<string>();
        foreach (Rune rune in key.EnumerateRunes()) scalars.Add(rune.ToString());
        if (scalars.Count < 3) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new List<string>(8);
        for (int i = 0; i + 2 < scalars.Count && tokens.Count < 8; i++)
        {
            string gram = scalars[i] + scalars[i + 1] + scalars[i + 2];
            if (seen.Add(gram))
                tokens.Add("\"" + gram.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"");
        }
        return string.Join(" AND ", tokens);
    }

    private TagDictionaryLookup Lookup(string input, TagDictionaryMatch match, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (match is not (TagDictionaryMatch.Exact or TagDictionaryMatch.Prefix or TagDictionaryMatch.Contains))
            throw new ArgumentException("Unsupported dictionary match.", nameof(match));
        if (!TagDictionaryKey.TryCreate(input, TagDictionaryTermKind.JapaneseLabel, out _))
            throw new ArgumentException("Invalid dictionary lookup.", nameof(input));
        if (!Directory.Exists(_root)) return new(null, [], false);
        using var lease = Acquire();
        var pointer = ReadPointer(Pointer);
        if (pointer.Current is not { } id) return new(null, [], false);
        using var c = Open(Db(id), SqliteOpenMode.ReadOnly);
        var snapshot = ReadSnapshot(c, id);
        var hits = new List<TagDictionaryHit>(MaxHits + 1);
        var handle = c.Handle ?? throw new InvalidOperationException("Dictionary connection closed.");
        using var interrupt = token.UnsafeRegister(static state => raw.sqlite3_interrupt((sqlite3)state!), handle);
        try
        {
            // Ordered per kind; exact/prefix use the unique covering key index.
            // Terms, not distinct canonical IDs, are returned with provenance.
            foreach (var kind in new[] { TagDictionaryTermKind.Canonical, TagDictionaryTermKind.Alias,
                TagDictionaryTermKind.JapaneseLabel })
            {
                token.ThrowIfCancellationRequested();
                if (hits.Count > MaxHits) break;
                if (!TagDictionaryKey.TryCreate(input, kind, out string key)) continue;
                using var cmd = c.CreateCommand();
                string? end = match == TagDictionaryMatch.Prefix ? PrefixEnd(key) : null;
                string? candidate = match == TagDictionaryMatch.Contains ? ContainsCandidateQuery(key) : null;
                const string projection = "SELECT t.raw,t.key,t.category,t.post_count,s.kind,s.raw ";
                const string orderedLimit = " ORDER BY s.key,s.tag_id,s.raw LIMIT $limit";
                if (candidate is not null)
                {
                    // CROSS JOIN fixes candidate-first loop order; FTS5 emits
                    // rowids, then point-read the authoritative term/tag.
                    // Do not LIMIT candidates before checking the literal.
                    cmd.CommandText = projection + """
                        FROM term_fts CROSS JOIN term s ON s.id=term_fts.rowid
                        CROSS JOIN tag t ON t.id=s.tag_id
                        WHERE term_fts MATCH $candidate AND s.kind=$kind AND instr(s.key,$key)>0
                        """ + orderedLimit;
                    cmd.Parameters.AddWithValue("$candidate", candidate);
                }
                else
                {
                    // Short explicit Contains has no trigram candidates:
                    // scan only this bounded dictionary kind, never assets.
                    string predicate = match switch
                    {
                        TagDictionaryMatch.Exact => "s.key=$key",
                        TagDictionaryMatch.Prefix => end is null ? "s.key >= $key" :
                            "s.key >= $key AND s.key < $end",
                        _ => "instr(s.key,$key)>0"
                    };
                    cmd.CommandText = projection + "FROM term s JOIN tag t ON t.id=s.tag_id WHERE s.kind=$kind AND " +
                        predicate + orderedLimit;
                }
                cmd.Parameters.AddWithValue("$kind", (int)kind);
                cmd.Parameters.AddWithValue("$key", key);
                if (end is not null) cmd.Parameters.AddWithValue("$end", end);
                cmd.Parameters.AddWithValue("$limit", MaxHits + 1 - hits.Count);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    token.ThrowIfCancellationRequested();
                    hits.Add(new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt64(3),
                        (TagDictionaryTermKind)r.GetInt32(4), r.GetString(5)));
                }
            }
            // Only enrich retained hits, once per canonical tag, using the
            // unique key index. Do not load alias payloads during sorting.
            if (snapshot.FormatVersion >= 3)
            {
                using var detail = c.CreateCommand();
                detail.CommandText = "SELECT label,aliases FROM tag WHERE key=$key";
                detail.Parameters.AddWithValue("$key", "");
                detail.Prepare();
                var cache = new Dictionary<string, (string? Label, IReadOnlyList<string> Aliases, int Count)>(StringComparer.Ordinal);
                for (int i = 0; i < Math.Min(hits.Count, MaxHits); i++)
                {
                    token.ThrowIfCancellationRequested();
                    var hit = hits[i];
                    if (!cache.TryGetValue(hit.CanonicalKey, out var info))
                    {
                        detail.Parameters["$key"].Value = hit.CanonicalKey;
                        using var reader = detail.ExecuteReader();
                        if (!reader.Read()) throw new InvalidDataException("Dictionary candidate disappeared.");
                        string label = reader.GetString(0), rawAliases = reader.GetString(1);
                        string[] aliases = rawAliases.Length == 0 ? [] : rawAliases.Split(',');
                        info = (label.Length == 0 ? null : label,
                            Array.AsReadOnly(aliases.Take(MaxDisplayedAliases).ToArray()), aliases.Length);
                        cache.Add(hit.CanonicalKey, info);
                    }
                    hits[i] = hit with { JapaneseLabel = info.Label, ReportedAliases = info.Aliases, ReportedAliasCount = info.Count };
                }
            }
        }
        catch (SqliteException) when (token.IsCancellationRequested)
        { throw new OperationCanceledException(token); }
        bool truncated = hits.Count > MaxHits;
        if (truncated) hits.RemoveAt(MaxHits);
        return new(snapshot, hits.AsReadOnly(), truncated);
    }
}
