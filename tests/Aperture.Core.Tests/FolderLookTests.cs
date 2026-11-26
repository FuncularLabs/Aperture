using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Whether a folder is there, gone or out of reach (0.9.3 review round 5, R nit 2; round 6, R F-1): what Move to's recent
/// folders are told by. Gone only where the nearest folder above it that's there can be listed, or a file stands in the
/// path; nothing found up to a drive's or share's root is a drive or share away.
/// </summary>
public class FolderLookTests
{
    [Fact]
    public void AFolderThatsThere_IsThere()
    {
        using var d = new TempDir();
        Assert.Equal(FolderPresence.There, FolderLook.Of(d.Path));
        Assert.Equal(FolderPresence.There, FolderLook.Of(d.Path + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void AFolderGone_WhoseFolderAboveIsThere_IsGone()
    {
        using var d = new TempDir();
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(d.Combine("Trips")));
    }

    [Fact]
    public void AFolderGone_WhoseFolderAboveIsGoneToo_IsGone()
    {
        // Review round 6, R F-1: "Trips 2025" renamed, so "Trips 2025\Paris" isn't there; the drive is.
        using var d = new TempDir();
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(d.Combine("Trips 2025", "Paris")));
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(d.Combine("a", "b", "c", "d")));
    }

    [Fact]
    public void AFileInItsPlace_IsGone()
    {
        using var d = new TempDir();
        var trips = d.Combine("Trips");
        File.WriteAllText(trips, "");
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(trips));
    }

    [Fact]
    public void AFileInTheFolderAbovesPlace_IsGone()
    {
        using var d = new TempDir();
        var trips = d.Combine("Trips");
        File.WriteAllText(trips, "");
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(Path.Combine(trips, "Paris")));
    }

    [Fact]
    public void AFolderGone_WhoseFolderAboveCantBeListed_IsOutOfReach()
    {
        // There, but this user may not list it: what's in it can't be told (as the indexer's look: not a verdict).
        using var d = new TempDir();
        var locked = d.Combine("Locked");
        Directory.CreateDirectory(locked);
        Acl.DenyListing(locked);
        try
        {
            Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(Path.Combine(locked, "Trips")));
            Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(Path.Combine(locked, "Trips", "Paris")));
        }
        finally
        {
            Acl.RestoreListing(locked);
        }
    }

    [Fact]
    public void AFolderOnADriveThatsAway_IsOutOfReach()
    {
        // A drive unplugged: Windows says "not found" up to its root, which isn't there either (review round 6, R F-1: the
        // case R4 names had no test).
        var letter = UnusedDriveLetter();
        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of($@"{letter}:\Photos\Trips"));
        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of($@"{letter}:\Trips"));
    }

    [Fact]
    public void AFolderOnAShareThatCantBeReached_IsOutOfReach() =>
        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(@"\\no-such-host.invalid\share\Trips"));

    // A letter no drive has here (a mapped drive that's disconnected still has its letter).
    private static char UnusedDriveLetter()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        for (var c = 'Z'; c >= 'D'; c--)
        {
            if (!used.Contains(c))
                return c;
        }
        throw new InvalidOperationException("every drive letter is in use here");
    }
}
