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

    // The bound on a recent folder's length, with room to spare (review round 21, R N-2 / D-1 [×2]): Windows' path calls
    // throw from 32,767 characters on a drive (review round 14, D F2: the tile menu's labels read the path; round 15) and
    // from 32,751 on a share, which it reads with a longer prefix (measured in round 21: the look said "can't be reached",
    // for good). One bound for every path, as MostLevels is: no picker gives a path near it.
    private const int LongestPath = 32_000;

    // The longest name any of Windows' volumes takes (NTFS, exFAT, FAT32, ReFS): a longer one is refused as a bad name,
    // which a look reads as out of reach, for good (review round 16, R F-2).
    private const int LongestName = 255;

    // The most folders deep a recent folder may be (review round 17, R F-1: a look climbs a folder a call, so one thousands
    // deep, a hand edit, held Move to and Delete for minutes and then overflowed the stack, at every click; lens R
    // measured 1,000 levels at 0.4 s, and no picker gives a path near it).
    private const int MostLevels = 1_000;

    // Whether a path is in the form Aperture writes a recent folder in (R5; review round 20): the folder picked, as Windows
    // reads it, so a drive's path (D:\, D:\Photos\Trips) or a share's (\\nas\photos, \\nas\photos\Trips), with backslashes
    // alone, each name one Windows reads as written (IsAName), at most 1,000 folders below its root, and shorter than the
    // bound. Anything else, a hand edit in another spelling (\\?\, \\.\, \??\, a /, a doubled separator, a . or ..), is
    // dropped as it's read. Told by its text alone, never on disk: the load runs as the window opens, and Windows' own read
    // of a path reads the disk for a ~ in it (round 18). Rounds 13–21 each found another spelling Windows refuses, kept and
    // read "can't be reached" for good: what Aperture writes is the one form there is to keep. Which names Windows reads as a
    // device's differs by its version (NUL on every one; CON, COM1 and more on some), so a device's name, in the folder or
    // above it, is found out at the folder's use, as Windows reads it, off the UI thread (round 21, R N-3; round 22, R-3).
    private static bool IsTheFormApertureWrites(string path)
    {
        if (path.Length >= LongestPath)
            return false;
        string[] names;
        int rootNames;
        if (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\')
        {
            names = path.Length == 3 ? [] : path[3..].Split('\\'); // D:\ and the folders below it
            rootNames = 0;
        }
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            names = path[2..].Split('\\'); // the server, the share, and the folders below them
            if (names.Length < 2)
                return false; // a server with no share
            rootNames = 2;
        }
        else
        {
            return false;
        }
        if (names.Length - rootNames > MostLevels)
            return false;
        for (var i = 0; i < names.Length; i++)
            if (!IsAName(names[i], last: i == names.Length - 1, belowTheRoot: i >= rootNames))
                return false;
        return true;
    }

    // A name Windows reads as written where it stands: not empty, no character it doesn't allow in a name, at most 255, not
    // "." or "..". Its trailing dots and spaces Windows reads away only from the last name (review round 21, R N-1: "Trips \Rome"
    // and "Trips..\Rome" are read as written, a NAS folder made on a Mac); before the last, it reads away a name's one last
    // dot after anything but a dot ("Trips.\Rome" is "Trips\Rome"), but not in a share's server or share ("\\nas.\photos").
    private static bool IsAName(string name, bool last, bool belowTheRoot)
    {
        if (name.Length is 0 or > LongestName || name.IndexOfAny(NotInAName) >= 0 || name is "." or "..")
            return false;
        if (last)
            return name[^1] is not ('.' or ' ');
        return !belowTheRoot || name[^1] != '.' || name[^2] == '.';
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

    // Each entry that's sound, merged as the history merges them (case twins one folder), the newest kept. Dropped (R5): one
    // of the wrong kind; one .NET can't read (review round 13, R F-2: a key it can't read passes alone, as at the top); and
    // one not used, or not dated (uses under 1, a time before 0); and one not in the form Aperture writes a recent folder in
    // (IsTheFormApertureWrites). All read as text: the load never touches the disk. A folder Windows reads as another for
    // any other reason (a device's name, in it or above it) is found out at its use, off the UI thread, and dropped then.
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
            if (path is null || uses is not > 0 || last is not >= 0 || !IsTheFormApertureWrites(path))
                continue;
            entries.Add(new MoveDestinationUse(path, uses.Value, last.Value));
        }
        return MoveHistory.Tidy(entries);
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
