namespace Aperture.Core.Library;

/// <summary>
/// Where this PC keeps the folders <see cref="FolderLabels"/> names: the user profile, and OneDrive's own roots (its
/// <c>OneDrive</c>, <c>OneDriveConsumer</c> and <c>OneDriveCommercial</c> environment variables, set by its client).
/// </summary>
public sealed record FolderContext(string? UserProfile, IReadOnlyList<string> OneDriveRoots)
{
    /// <summary>This PC's.</summary>
    public static FolderContext Current { get; } = new(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : null,
        [.. new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }
            .Select(Environment.GetEnvironmentVariable)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .Distinct(StringComparer.OrdinalIgnoreCase)]);
}

/// <summary>
/// Tells apart folders that show the same name (0.9.3 item 6): two top-level "Pictures", one in the user profile and one
/// in Dropbox, read "Pictures (User profile)" and "Pictures (Dropbox)". Pure: paths are read as text, never on disk.
/// </summary>
public static class FolderLabels
{
    private const string Step = " › ";

    /// <summary>
    /// One label per folder, in order: "" for a name no other folder in the list shows (case-insensitively); else, by
    /// the first rule that tells it apart from the others of its name —
    /// <list type="number">
    /// <item>the cloud folder it's in, by that folder's name ("Dropbox", "OneDrive - Contoso", "Google Drive", "iCloud
    /// Drive", "Box"), or "User profile" for a folder directly in the profile, or its parent's name, or its drive
    /// ("D:") at a drive's root;</item>
    /// <item>for one in a cloud folder, the path below it added ("Dropbox › Family");</item>
    /// <item>its parent's full path.</item>
    /// </list>
    /// Only the folders still alike after a rule take the next.
    /// </summary>
    public static IReadOnlyList<string> Disambiguate(IReadOnlyList<(string Name, string Path)> folders, FolderContext context)
    {
        var labels = new string[folders.Count];
        Array.Fill(labels, "");
        var groups = Enumerable.Range(0, folders.Count)
            .GroupBy(i => (folders[i].Name ?? "").Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1);
        foreach (var group in groups)
        {
            var members = group.ToList();
            var places = members.ToDictionary(i => i, i => Place.Of(folders[i].Path, context));
            foreach (var i in members)
                labels[i] = places[i].Short;
            foreach (var i in StillAlike(members, labels))
                labels[i] = places[i].Long;
            foreach (var i in StillAlike(members, labels))
                labels[i] = places[i].Parent;
        }
        return labels;
    }

    private static List<int> StillAlike(List<int> members, string[] labels) =>
        [.. members.GroupBy(i => labels[i], StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).SelectMany(g => g)];

    // Where a folder is: the three labels, coarsest first.
    private readonly record struct Place(string Short, string Long, string Parent)
    {
        public static Place Of(string path, FolderContext context)
        {
            var folder = Trim(FileMoves.WithoutPrefix(path ?? "")); // a library folder kept with \\?\: review round 27, R-3
            var parent = Path.GetDirectoryName(folder);
            if (string.IsNullOrEmpty(parent))
                return new Place(folder, folder, folder); // a drive or a share itself: its path is its name
            var parentPath = Trim(parent);

            // The nearest cloud folder holding it (its parent or above).
            for (var at = parentPath; !string.IsNullOrEmpty(at); at = Up(at))
            {
                if (CloudName(at, context) is { } cloud)
                {
                    // The path below it, as text (GetRelativePath read the disk for a ~ name: a NAS away held the tile
                    // menu 42 s: 0.9.3 review round 18, R F-2): at is the text of one of its parents.
                    var below = parentPath.Length > at.Length ? parentPath[at.Length..] : "";
                    var names = below.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                    var longer = names.Length == 0 ? cloud : cloud + Step + string.Join(Step, names);
                    return new Place(cloud, longer, parentPath);
                }
            }
            if (context.UserProfile is { } profile && Same(parentPath, profile))
                return new Place("User profile", "User profile", parentPath);
            if (IsRoot(parentPath))
                return new Place(parentPath, parentPath, parentPath); // "E:", or \\server\share
            var name = Path.GetFileName(parentPath);
            return new Place(name, name, parentPath);
        }

        private static string? Up(string folder) => Path.GetDirectoryName(folder) is { Length: > 0 } up ? Trim(up) : null;
    }

    // The name a cloud folder goes by, or null for a folder that isn't one.
    private static string? CloudName(string folder, FolderContext context)
    {
        var name = Path.GetFileName(folder);
        if (context.OneDriveRoots.Any(r => Same(folder, r)))
            return name.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase) ? name : "OneDrive";
        if (string.Equals(name, "Dropbox", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Dropbox (", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "OneDrive", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("OneDrive - ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "Google Drive", StringComparison.OrdinalIgnoreCase))
            return name;
        if (string.Equals(name, "iCloudDrive", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "iCloud Drive", StringComparison.OrdinalIgnoreCase))
            return "iCloud Drive";
        // Names too plain to take anywhere: Box Drive's folder in the profile; Google Drive's "My Drive" and "Shared drives"
        // at its drive's root (G:).
        var parent = Path.GetDirectoryName(folder);
        if (string.Equals(name, "Box", StringComparison.OrdinalIgnoreCase)
            && parent is not null && context.UserProfile is { } profile && Same(parent, profile))
            return "Box";
        if ((string.Equals(name, "My Drive", StringComparison.OrdinalIgnoreCase)
             || string.Equals(name, "Shared drives", StringComparison.OrdinalIgnoreCase))
            && parent is not null && IsRoot(Trim(parent)))
            return "Google Drive";
        return null;
    }

    private static bool IsRoot(string path) =>
        string.Equals(Trim(Path.GetPathRoot(path) ?? ""), path, StringComparison.OrdinalIgnoreCase);

    private static bool Same(string a, string b) => string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);

    // "D:\" is "D:"; "C:\Photos\" is "C:\Photos" (a share's root, \\server\share\, is "\\server\share").
    private static string Trim(string path)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return trimmed.Length == 0 ? path : trimmed;
    }
}
