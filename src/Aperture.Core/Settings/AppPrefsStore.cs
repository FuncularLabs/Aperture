using System.Text.Json;
using Aperture.Core.Library;

namespace Aperture.Core.Settings;

/// <summary>A folder Move to… has moved files into: how often, and when last (UTC ticks).</summary>
public sealed record MoveDestinationUse(string Path, int Uses, long LastUsedTicks);

/// <summary>
/// Preferences that belong to the user, not to a library (0.9.3): whether Delete asks before sending files to the Recycle
/// Bin (item 3), and Move to's recent folders (item 2).
/// </summary>
public sealed record AppPrefs(bool AskBeforeDeleting, IReadOnlyList<MoveDestinationUse> MoveDestinations)
{
    /// <summary>Asks before deleting; no recent folders.</summary>
    public static AppPrefs Default { get; } = new(true, []);
}

/// <summary>
/// Keeps <see cref="AppPrefs"/> beside the library list, app-wide: one store per process holds the current preferences, and
/// every library's view reads and writes them through it (a switch makes a new view, not a new store). Read leniently, as
/// <see cref="PlaybackPrefsStore"/> is: a missing or corrupt file is the default; one bad entry is dropped and the rest
/// kept. Saved whole, through a file beside it; a save that fails keeps the session's value and leaves the file as it was.
/// </summary>
public sealed class AppPrefsStore
{
    /// <summary>The file's name.</summary>
    public const string FileName = "preferences.json";

    private readonly object _gate = new();
    private AppPrefs? _current;

    /// <summary>A store kept in <paramref name="path"/>.</summary>
    public AppPrefsStore(string path) => FilePath = path;

    private AppPrefsStore() => _current = AppPrefs.Default; // in memory

    /// <summary>The file it's kept in; <c>null</c> for one kept in memory.</summary>
    public string? FilePath { get; }

    /// <summary>A store that keeps what it's given in memory only (a view without the app's: tests).</summary>
    public static AppPrefsStore InMemory() => new();

    /// <summary>Where the app keeps it: beside the library list, or in the one library <c>APERTURE_DATA_DIR</c> pins.</summary>
    public static string PathFor(string? pinnedDataDir, string librariesDir) =>
        Path.Combine(pinnedDataDir ?? librariesDir, FileName);

    /// <summary>The preferences now: read from the file the first time, then as changed.</summary>
    public AppPrefs Current
    {
        get
        {
            lock (_gate)
                return _current ??= Load();
        }
    }

    /// <summary>Changes the preferences and saves them at once.</summary>
    public void Update(Func<AppPrefs, AppPrefs> change)
    {
        lock (_gate)
        {
            _current = change(_current ?? Load());
            Save(_current);
        }
    }

    private AppPrefs Load()
    {
        if (FilePath is null)
            return AppPrefs.Default;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return AppPrefs.Default;
            var ask = AppPrefs.Default.AskBeforeDeleting;
            IReadOnlyList<MoveDestinationUse> destinations = [];
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                // One value at a time, any case: what's there and of the right kind is kept, the rest is the default. A key
                // JSON allows and .NET can't read (half a surrogate pair, escaped) is passed over alone (review round 13, R F-2).
                if (!TryName(property, out var name))
                    continue;
                if (string.Equals(name, "askBeforeDeleting", StringComparison.OrdinalIgnoreCase))
                {
                    if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        ask = property.Value.GetBoolean();
                }
                else if (string.Equals(name, "moveDestinations", StringComparison.OrdinalIgnoreCase)
                         && property.Value.ValueKind == JsonValueKind.Array)
                {
                    destinations = Destinations(property.Value);
                }
            }
            return new AppPrefs(ask, destinations);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException
                                   or ArgumentException or NotSupportedException)
        {
            return AppPrefs.Default; // missing, unreadable or not JSON
        }
    }

    private static readonly char[] NotInAName = Path.GetInvalidFileNameChars();

    // The length at which Windows' path calls throw (review round 14, D F2: the tile menu's labels read the path; lens R,
    // round 15, measured them throwing from 32,767 characters on): a path that long is dropped.
    private const int LongestPath = 32_767;

    // A name Windows doesn't take: a character it doesn't allow in a path (a NUL, a control character, |), or in a folder's
    // name after the path's root (<, >, ", *, ?, :), or in a share's server and share names (review round 15, D F3); or a
    // name longer than any volume takes (review round 16, R F-2); or, in a spelling Windows takes as written (\\?\, \??\),
    // a . or .. name, a / in a name, or an empty name (a doubled separator) but a trailing one, which it refuses there
    // (review round 18, D F-2; round 19, R N-1 / D F-1). A long path's \\?\ keeps its ? (review round 14, R-3: the path's
    // list alone let <, *, ? by).
    private static bool HasANameWindowsDoesntTake(string path)
    {
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return true;
        var root = Path.GetPathRoot(path) ?? "";
        var literal = IsAsWritten(path);
        var rest = path[root.Length..];
        if (literal && rest.StartsWith(Path.DirectorySeparatorChar) && !root.EndsWith(Path.DirectorySeparatorChar))
            rest = rest[1..]; // the separator after a share's root (\\?\UNC\server\share\…)
        var names = literal
            ? rest.Split(Path.DirectorySeparatorChar) // a / is a name's own there: refused (it's not a name's character)
            : rest.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (literal && names.SkipLast(1).Any(name => name.Length == 0))
            return true;
        return names.Concat(ShareNames(root))
            .Any(name => name.Length > LongestName || name.IndexOfAny(NotInAName) >= 0 || literal && name is "." or "..");
    }

    // A path in a spelling Windows takes as written, its names unread (\\?\, \??\).
    private static bool IsAsWritten(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\??\", StringComparison.Ordinal);

    // The most folders deep a recent folder may be (review round 17, R F-1: a look climbs a folder a call, so one thousands
    // deep, a hand edit, held Move to and Delete for minutes and then overflowed the stack, at every click; lens R
    // measured 1,000 levels at 0.4 s, and no picker gives a path near it).
    private const int MostLevels = 1_000;

    // The folders below a path's root.
    private static int LevelsOf(string path) => NamesBelowTheRoot(path).Length;

    private static string[] NamesBelowTheRoot(string path) =>
        path[(Path.GetPathRoot(path) ?? "").Length..]
            .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

    // A path Windows reads as another, told by its text alone: a name ending in a dot or a space (. and .. among them; a
    // path spelt to be taken as written, \\?\ or \??\, isn't read as another: its . and .. are refused, above). Never on disk: the load runs as the window opens, and Windows' own read (GetFullPath)
    // reads the disk for a ~ in the path, a share away for 42 s (review round 18, R F-1). Anything else Windows reads as
    // another (a device's name) is found out at the folder's use, off the UI thread, and dropped then.
    private static bool ReadAsAnotherByItsText(string path) =>
        !IsAsWritten(path) && NamesBelowTheRoot(path).Any(name => name[^1] is '.' or ' ');

    // The longest name any of Windows' volumes takes (NTFS, exFAT, FAT32, ReFS): a longer one is refused as a bad name,
    // which a look reads as out of reach, for good (review round 16, R F-2).
    private const int LongestName = 255;

    // A share's root, however it's spelt (\\server\share, \\?\UNC\server\share, \\.\UNC\server\share, \??\UNC\server\share:
    // review round 16, R F-1): its server and share names; none for any other root (C:\, \\?\C:\, \\.\C:\).
    private static string[] ShareNames(string root)
    {
        string[] uncs = [@"\\?\UNC\", @"\\.\UNC\", @"\??\UNC\"];
        var names = uncs.FirstOrDefault(u => root.StartsWith(u, StringComparison.OrdinalIgnoreCase)) is { } unc ? root[unc.Length..]
            : root.StartsWith(@"\\?\", StringComparison.Ordinal) || root.StartsWith(@"\\.\", StringComparison.Ordinal) ? null
            : root.StartsWith(@"\\", StringComparison.Ordinal) ? root[2..]
            : null;
        return names?.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries) ?? [];
    }

    // A string, unless it's one .NET can't read (half a surrogate pair, escaped): then none.
    private static string? TryString(JsonElement value)
    {
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    // A property's name, unless it's one .NET can't read as a string (half a surrogate pair, escaped).
    private static bool TryName(JsonProperty property, out string name)
    {
        try
        {
            name = property.Name;
            return true;
        }
        catch (InvalidOperationException)
        {
            name = "";
            return false;
        }
    }

    // Each entry that's sound, merged as the history merges them (case twins one folder), the newest kept. Dropped (R5): a
    // path that isn't fully qualified (it would be read against whatever folder the process is in); one .NET can't read
    // (review round 13, R F-2: a key it can't read passes alone, as at the top); one holding a name Windows doesn't take (a
    // character it doesn't allow, in a folder's name or a share's; a name longer than a volume takes); one as long as
    // Windows' calls throw at; one Windows reads as another by its text (a trailing dot or space, a . or .., which Move to
    // would refuse at every use: review round 17, D F-1; by its text alone: round 18, R F-1); and one more than 1,000
    // folders deep (review round 17, R F-1). All read as text: the load never touches the disk.
    private static IReadOnlyList<MoveDestinationUse> Destinations(JsonElement array)
    {
        var entries = new List<MoveDestinationUse>();
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            string? path = null;
            int? uses = null;
            long? last = null;
            foreach (var p in entry.EnumerateObject())
            {
                if (!TryName(p, out var name))
                    continue; // a key .NET can't read passes alone, as at the top (a path's can't be read, so there's no path)
                if (string.Equals(name, "path", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                    path = TryString(p.Value);
                else if (string.Equals(name, "uses", StringComparison.OrdinalIgnoreCase)
                         && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var u))
                    uses = u;
                else if (string.Equals(name, "lastUsed", StringComparison.OrdinalIgnoreCase)
                         && p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt64(out var t))
                    last = t;
            }
            if (string.IsNullOrWhiteSpace(path) || uses is not > 0 || last is not >= 0
                || path.Length >= LongestPath || HasANameWindowsDoesntTake(path) || !IsFullyQualified(path)
                || ReadAsAnotherByItsText(path) || LevelsOf(path) > MostLevels)
                continue;
            entries.Add(new MoveDestinationUse(path, uses.Value, last.Value));
        }
        return MoveHistory.Tidy(entries);
    }

    private static bool IsFullyQualified(string path)
    {
        try
        {
            return Path.IsPathFullyQualified(path);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private void Save(AppPrefs prefs)
    {
        if (FilePath is null)
            return;
        var tmp = FilePath + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(tmp, JsonSerializer.Serialize(new
            {
                askBeforeDeleting = prefs.AskBeforeDeleting,
                moveDestinations = prefs.MoveDestinations.Select(d => new { path = d.Path, uses = d.Uses, lastUsed = d.LastUsedTicks }),
            }));
            File.Move(tmp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A read-only or locked file, a folder that can't be made: the session keeps its value; the file stays.
            try { File.Delete(tmp); }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
    }
}
