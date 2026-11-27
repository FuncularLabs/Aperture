using Aperture.Core.Models;

namespace Aperture.Core.Library;

/// <summary>A folder of another library, as Move to… needs it: its path, and whether it indexes its subfolders.</summary>
public sealed record LibraryFolder(string Path, bool Recursive);

/// <summary>Another library (not the one open) and its folders, read from its own files.</summary>
public sealed record OtherLibrary(string Name, IReadOnlyList<LibraryFolder> Folders);

public enum MoveDestinationKind
{
    /// <summary>A folder this library indexes: no question.</summary>
    ThisLibrary,

    /// <summary>Under one of this library's folders, which doesn't include its subfolders: not indexed.</summary>
    NotIndexedHere,

    /// <summary>A folder another library indexes.</summary>
    OtherLibrary,

    /// <summary>In no library.</summary>
    NoLibrary,
}

/// <summary>
/// Where a Move to… folder is (0.9.2 M2). A folder this library indexes is one of its folders, or inside one that
/// includes its subfolders — hidden subfolders and unticked folders count — by the deepest such folder;
/// <see cref="FolderPath"/> is then built from that folder's own path, as a row's full path is. Folders are compared by
/// their full paths, in any case; a folder reached by another name (a junction, a mapped drive) isn't recognised.
/// </summary>
public sealed record MoveDestination(MoveDestinationKind Kind, string FolderPath)
{
    public long? RootId { get; init; }

    /// <summary>The folder's path inside <see cref="RootId"/>'s folder ("" for that folder itself).</summary>
    public string RelDir { get; init; } = "";

    /// <summary>For <see cref="MoveDestinationKind.NotIndexedHere"/>: the folder of this library it's under.</summary>
    public Root? UnderRoot { get; init; }

    /// <summary>For <see cref="MoveDestinationKind.OtherLibrary"/>: that library's name.</summary>
    public string? LibraryName { get; init; }

    public static MoveDestination Classify(string folder, IEnumerable<Root> roots, IEnumerable<OtherLibrary>? others)
    {
        var path = Normalize(folder);
        Root? indexedBy = null;
        var indexedByLength = -1;
        var rel = "";
        Root? under = null;
        var underRel = "";
        foreach (var root in roots)
        {
            var rootPath = Normalize(root.Path);
            if (!Contains(rootPath, path, out var inside))
                continue;
            if (inside.Length == 0 || root.Recursive)
            {
                if (rootPath.Length > indexedByLength)
                    (indexedBy, indexedByLength, rel) = (root, rootPath.Length, inside);
            }
            else if (under is null)
                (under, underRel) = (root, inside);
        }
        if (indexedBy is not null)
        {
            return new MoveDestination(MoveDestinationKind.ThisLibrary,
                rel.Length == 0 ? indexedBy.Path : Path.Combine(indexedBy.Path, rel)) { RootId = indexedBy.Id, RelDir = rel };
        }

        foreach (var library in others ?? [])
        foreach (var libraryFolder in library.Folders)
        {
            if (Contains(Normalize(libraryFolder.Path), path, out var inside) && (inside.Length == 0 || libraryFolder.Recursive))
                return new MoveDestination(MoveDestinationKind.OtherLibrary, path) { LibraryName = library.Name };
        }

        // Under a folder of this library that doesn't index it: built from that folder's own spelling too, so the files' tags
        // are kept under the path its rows will have once it does (review round 27, R-1: a folder kept with \\?\).
        return under is not null
            ? new MoveDestination(MoveDestinationKind.NotIndexedHere, Path.Combine(under.Path, underRel)) { UnderRoot = under }
            : new MoveDestination(MoveDestinationKind.NoLibrary, path);
    }

    // Compared without the \\?\ a long path may be spelt in (0.9.3 review round 26, D-1): a library folder added as the picker
    // gives one of 260 characters or more keeps it, and a folder picked (spelt without it since round 23) or recent (kept
    // without it) was in no library; the folder is then built from the library folder's own spelling, as a row's path is.
    private static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(FileMoves.WithoutPrefix(Path.GetFullPath(path)));

    // Whether child is parent or inside it, and if so its path inside it.
    private static bool Contains(string parent, string child, out string inside)
    {
        inside = "";
        if (string.Equals(parent, child, StringComparison.OrdinalIgnoreCase))
            return true;
        var prefix = Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar;
        if (!child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        inside = child[prefix.Length..];
        return true;
    }
}
