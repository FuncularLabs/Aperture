using Aperture.Core.Storage;

namespace Aperture.Core.Library;

/// <summary>A folder as a look at it finds it.</summary>
public enum FolderPresence
{
    /// <summary>There.</summary>
    There,

    /// <summary>Not there, and the folder above it can be listed: gone.</summary>
    Gone,

    /// <summary>
    /// Can't be told: a drive unplugged, a share asleep, a VPN down, a look refused. Not a verdict (taxonomy 13: a host
    /// outage is not "gone").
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
        try
        {
            var attributes = File.GetAttributes(folder);
            return attributes.HasFlag(FileAttributes.Directory) ? FolderPresence.There : FolderPresence.Gone; // a file in its place
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            // Not there: gone only if the folder above it can be listed (a drive or share away says "not found" too).
            var above = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(folder));
            return above is not null && CatalogRegistry.FolderIsReachable(above) ? FolderPresence.Gone : FolderPresence.OutOfReach;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return FolderPresence.OutOfReach;
        }
    }
}
