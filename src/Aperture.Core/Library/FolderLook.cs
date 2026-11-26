using Aperture.Core.Indexing;

namespace Aperture.Core.Library;

/// <summary>A folder as a look at it finds it.</summary>
public enum FolderPresence
{
    /// <summary>There (listed, or there and this user may not list it: a move into it finds out).</summary>
    There,

    /// <summary>
    /// Not there, where that can be told: the nearest folder above it that's there can be listed, a file stands in its
    /// place or a folder's above it, or it's a link to a folder deleted on a drive that's there (or below one).
    /// </summary>
    Gone,

    /// <summary>
    /// Can't be told: a drive unplugged or a share asleep (nothing found up to its root), a VPN down, a look refused, a
    /// folder above it there that can't be listed, a link to a drive or share that's away. Not a verdict (taxonomy 13: a
    /// host outage is not "gone").
    /// </summary>
    OutOfReach,
}

/// <summary>
/// Whether a folder is there, gone, or out of reach (0.9.3 review round 5): Directory.Exists can't tell these apart (it
/// says false for a folder gone and for one out of reach alike, and true for a link whose folder was deleted or whose drive
/// is away), and Move to forgot a recent folder on a share that was only asleep. Told by the indexer's own look
/// (<see cref="Indexer.Absence"/>), not a second copy of its rules (review round 6, R F-1: a folder whose folder above was
/// renamed too; round 7, D-1: links). Blocks on a share that doesn't answer: call it off the UI thread.
/// </summary>
public static class FolderLook
{
    public static FolderPresence Of(string folder) => Of(folder, File.GetAttributes);

    /// <summary>
    /// Test seam: how a path's attributes are read (a failed or refused look can't be made on a disk here: Windows reads a
    /// path's attributes past a folder's deny; review round 7, R N-1).
    /// </summary>
    internal static FolderPresence Of(string folder, Func<string, FileAttributes> readAttributes)
    {
        try
        {
            return new Indexer.Absence { ReadAttributes = readAttributes }.FolderAt(folder) switch
            {
                Indexer.Absence.Look.There => FolderPresence.There,
                Indexer.Absence.Look.Gone => FolderPresence.Gone,
                _ => FolderPresence.OutOfReach,
            };
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return FolderPresence.OutOfReach; // a path Windows won't look at (empty, say): no verdict
        }
    }
}
