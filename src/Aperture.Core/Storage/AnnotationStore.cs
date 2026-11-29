using System.Text.Json;
using Microsoft.Data.Sqlite;
using Aperture.Core.Annotations;
using Aperture.Core.Library;
using Aperture.Core.Models;

namespace Aperture.Core.Storage;

/// <summary>
/// Tags + notes per file, keyed by absolute path (case-insensitive as SQLite's NOCASE is: ASCII letters only) so they
/// survive re-indexing and removing/re-adding a root. Tags are stored as a JSON
/// array. Deleting all tags and clearing the note removes the row.
/// </summary>
public sealed class AnnotationStore
{
    private readonly ApertureDatabase _db;
    private readonly TagStatsStore _stats;
    private readonly Lock _seedLock = new();
    private bool _seeded;

    public AnnotationStore(ApertureDatabase database)
    {
        _db = database;
        _stats = new TagStatsStore(database);
    }

    /// <summary>A file's tags and note, under either spelling of its path (<see cref="PathSpellings"/>): the newer of two rows.</summary>
    public Annotation Get(string path) =>
        Newest(path) is { } r
            ? new Annotation { Tags = ParseTags(r.Tags), Note = r.Note }
            : Annotation.Empty;

    // The newest of the rows a path's tags may be kept under: its spellings, with the \\?\ a long library folder is kept in
    // and without it (0.9.3 review round 29).
    private AnnotationRow? Newest(string path)
    {
        AnnotationRow? newest = null;
        foreach (var spelling in PathSpellings.Of(path))
            if (_db.Provider.Get<AnnotationRow>(spelling) is { } r && (newest is null || r.UpdatedTicks > newest.UpdatedTicks))
                newest = r;
        return newest;
    }

    /// <summary>
    /// Every annotation keyed by path — cached by the UI (loaded again after edits), which compares paths with every
    /// letter's case folded. The column folds only ASCII letters', so two rows can be one path to the UI ("Été\a.jpg" and
    /// "été\a.jpg": a folder renamed so in Explorer, the file tagged again; or "σ.jpg" and "ς.jpg"): the one written last
    /// is kept, under its own path, so what's written back through the key (a tag renamed or deleted, an export) reaches
    /// that row and only it; the other stays as it is, not shown. The load never fails on them, which stopped the library
    /// opening (0.9.2 review rounds 21–23; merging such rows is a task of its own). The prefix aside too: a file's rows with and
    /// without the \\?\ a long library folder is kept in are one (the newer shown), and the dictionary's lookups ignore it, so
    /// a tile reads its tags under its folder's spelling whichever they're kept under (0.9.3 review round 29).
    /// </summary>
    public Dictionary<string, Annotation> GetAll()
    {
        var kept = new Dictionary<string, (long Ticks, Annotation Annotation)>(PathSpellings.Comparer);
        foreach (var r in _db.Provider.GetList<AnnotationRow>())
            if (!kept.TryGetValue(r.Path, out var other) || r.UpdatedTicks > other.Ticks)
            {
                // Under the kept row's own spelling: what's written through the key reaches that row, not the other
                // (round 22, R F-2: a dictionary keeps the key it was first given).
                kept.Remove(r.Path);
                kept[r.Path] = (r.UpdatedTicks, new Annotation { Tags = ParseTags(r.Tags), Note = r.Note });
            }
        return kept.ToDictionary(p => p.Key, p => p.Value.Annotation, PathSpellings.Comparer);
    }

    /// <summary>Distinct tags across all files, for pick lists / autocomplete.</summary>
    public List<string> GetAllTags()
    {
        var tags = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var annotation in GetAll().Values)
            foreach (var tag in annotation.Tags)
                tags.Add(tag);
        return [.. tags];
    }

    /// <summary>
    /// Tag -> number of files carrying it: with <paramref name="held"/>, only those files, each once under either spelling
    /// (0.9.4, Paul's answer A: the rest are kept, not counted).
    /// </summary>
    public Dictionary<string, int> GetTagCounts(IEnumerable<string>? held = null)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var annotation in Of(held))
            foreach (var tag in annotation.Tags)
                counts[tag] = counts.GetValueOrDefault(tag) + 1;
        return counts;
    }

    private IEnumerable<Annotation> Of(IEnumerable<string>? held)
    {
        var all = GetAll();
        if (held is null)
            return all.Values;
        var once = new HashSet<string>(PathSpellings.Comparer);
        return [.. held.Where(once.Add).Select(all.GetValueOrDefault).OfType<Annotation>()];
    }

    /// <summary>Renames a tag across every file. Renaming onto an existing tag merges them.</summary>
    public void RenameTag(string oldTag, string newTag)
    {
        newTag = newTag.Trim();
        if (newTag.Length == 0 || string.Equals(oldTag, newTag, StringComparison.Ordinal))
            return;

        foreach (var (path, annotation) in GetAll())
        {
            if (!annotation.Tags.Any(t => Ci.Equals(t, oldTag)))
                continue;
            var tags = annotation.Tags
                .Select(t => Ci.Equals(t, oldTag) ? newTag : t)
                .Distinct(Ci)
                .ToList();
            Save(path, tags, annotation.Note);
        }
    }

    /// <summary>Removes a tag from every file.</summary>
    public void DeleteTag(string tag)
    {
        foreach (var (path, annotation) in GetAll())
        {
            if (!annotation.Tags.Any(t => Ci.Equals(t, tag)))
                continue;
            Save(path, annotation.Tags.Where(t => !Ci.Equals(t, tag)).ToList(), annotation.Note);
        }
    }

    private static readonly StringComparer Ci = StringComparer.OrdinalIgnoreCase;

    /// <summary>Current tags across all files, ordered by recency of use (most recent first).</summary>
    public List<string> GetTagsByRecency()
    {
        EnsureSeeded();
        var stats = _stats.GetAll();
        return GetAllTags()
            .OrderByDescending(t => stats.TryGetValue(t, out var s) ? s.LastUsedTicks : 0L)
            .ThenByDescending(t => stats.TryGetValue(t, out var s) ? s.UseCount : 0)
            .ThenBy(t => t, Ci)
            .ToList();
    }

    /// <summary>Current tags with their item count and last-used timestamp (for quick-picks); with <paramref name="held"/>, as <see cref="GetTagCounts"/>.</summary>
    public List<TagUsage> GetTagUsage(IEnumerable<string>? held = null)
    {
        EnsureSeeded();
        var stats = _stats.GetAll();
        return GetTagCounts(held)
            .Select(kv => new TagUsage(kv.Key, kv.Value, stats.TryGetValue(kv.Key, out var s) ? s.LastUsedTicks : 0L))
            .ToList();
    }

    /// <summary>One-time migration: rewrite existing tags to the hyphenated form. Guarded by user_version.</summary>
    public void EnsureHyphenated()
    {
        using var conn = _db.OpenMetadata();
        using (var check = conn.CreateCommand())
        {
            check.CommandText = "PRAGMA user_version;";
            if (Convert.ToInt64(check.ExecuteScalar()) >= 1)
                return;
        }

        foreach (var (path, annotation) in GetAll())
        {
            var hyphenated = annotation.Tags
                .Select(TagNormalizer.Normalize).Where(t => t.Length > 0).Distinct(Ci).ToList();
            if (!hyphenated.SequenceEqual(annotation.Tags, Ci))
                Save(path, hyphenated, annotation.Note);
        }

        using (var reset = conn.CreateCommand())
        {
            reset.CommandText = "DELETE FROM tag_stats; PRAGMA user_version = 1;";
            reset.ExecuteNonQuery();
        }
        _seeded = false; // re-seed the recency stats from the migrated (hyphenated) tags
    }

    private void EnsureSeeded()
    {
        if (_seeded)
            return;
        lock (_seedLock)
        {
            if (_seeded)
                return;
            _stats.EnsureSeeded(json => ParseTags(json));
            _seeded = true;
        }
    }

    public void Save(string path, IReadOnlyList<string> tags, string note)
    {
        var cleanTags = tags
            .Select(TagNormalizer.Normalize) // multi-word tags become hyphenated
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var cleanNote = note?.Trim() ?? "";

        // Tags newly present on this item get their recency bumped (never on removal).
        EnsureSeeded();
        var existing = Get(path).Tags;
        var added = cleanTags.Where(t => !existing.Any(e => Ci.Equals(e, t))).ToList();

        var p = _db.Provider;
        // Kept by the path without the prefix; a row under its other spelling (a library made before, or a tile in a folder
        // kept with it) is replaced: one row a file (0.9.3 review round 29).
        var spellings = PathSpellings.Of(path);
        var key = spellings[0];

        // Nothing left to store → remove the rows (FunkyORM requires a transaction for deletes).
        if (cleanTags.Count == 0 && cleanNote.Length == 0)
        {
            p.BeginTransaction();
            try
            {
                foreach (var spelling in spellings)
                    p.Delete<AnnotationRow>(a => a.Path == spelling);
                p.CommitTransaction();
            }
            catch
            {
                p.RollbackTransaction();
                throw;
            }
            return;
        }

        // Upsert keyed by path (string [Key]): update in place, else insert; then the other spelling's row goes.
        var json = JsonSerializer.Serialize(cleanTags);
        var now = DateTime.UtcNow.Ticks;
        p.BeginTransaction();
        try
        {
            if (p.Get<AnnotationRow>(key) is { } row)
            {
                row.Tags = json;
                row.Note = cleanNote;
                row.UpdatedTicks = now;
                p.Update(row);
            }
            else
            {
                p.Insert(new AnnotationRow { Path = key, Tags = json, Note = cleanNote, UpdatedTicks = now });
            }
            foreach (var spelling in spellings.Skip(1))
                p.Delete<AnnotationRow>(a => a.Path == spelling);
            p.CommitTransaction();
        }
        catch
        {
            p.RollbackTransaction();
            throw;
        }

        if (added.Count > 0)
            _stats.RecordUse(added);
    }

    private static List<string> ParseTags(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }
}
