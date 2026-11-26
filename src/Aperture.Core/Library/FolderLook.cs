using Aperture.Core.Storage;

namespace Aperture.Core.Library;

/// <summary>A folder as a look at it finds it.</summary>
public enum FolderPresence
{
    /// <summary>There.</summary>
    There,

    /// <summary>
    /// Not there: the nearest folder above it that's there can be listed, or a file stands in its place or a folder's above
    /// it.
    /// </summary>
    Gone,

    /// <summary>
    /// Can't be told: a drive unplugged or a share asleep (nothing found up to its root), a VPN down, a look refused, a
    /// folder above it there that can't be listed. Not a verdict (taxonomy 13: a host outage is not "gone").
    /// </summary>
    OutOfReach,
}

/// <summary>
/// Whether a folder is there, gone, or out of reach (0.9.3 review round 5): Directory.Exists says false for all but the
/// first, and Move to forgot a recent folder on a share that was only asleep. Blocks on a share that doesn't answer: call it
/// off the UI thread.
/// </summary>
public static class FolderLook
{
    public static FolderPresence Of(string folder)
    {
        // The folder, then, while a path isn't found, each folder above it, as the indexer climbs (review round 6, R F-1: a
        // folder whose folder above was renamed too is gone, its drive there). A drive or share away says "not found" too,
        // up to its root: nothing found there is out of reach.
        var path = Path.TrimEndingDirectorySeparator(folder);
        for (var at = path; at is not null; at = Path.GetDirectoryName(at))
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(at);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                continue; // not there: the folder above it tells
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return FolderPresence.OutOfReach; // a look that failed or was refused: no verdict
            }
            if (!attributes.HasFlag(FileAttributes.Directory))
                return FolderPresence.Gone; // a file in its place, or in a folder's above it
            if (string.Equals(at, path, StringComparison.Ordinal))
                return FolderPresence.There;
            return CatalogRegistry.FolderIsReachable(at) ? FolderPresence.Gone : FolderPresence.OutOfReach;
        }
        return FolderPresence.OutOfReach;
    }
}
