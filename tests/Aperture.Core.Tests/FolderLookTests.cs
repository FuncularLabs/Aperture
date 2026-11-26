using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Whether a folder is there, gone or out of reach (0.9.3 review round 5, R nit 2; round 6, R F-1): what Move to's recent
/// folders are told by, the indexer's own look (round 7). Gone only where the nearest folder above it that's there can be
/// listed, a file stands in the path, or it's a link to a folder deleted on a drive that's there (or a folder below one);
/// nothing found up to a drive's or share's root is a drive or share away.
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
    public void AFolderThatsThere_ButCantBeListed_IsThere()
    {
        // This user may not list it, but it's there: a move into it finds out (as before revision 8).
        using var d = new TempDir();
        var locked = d.Combine("Locked");
        Directory.CreateDirectory(locked);
        Acl.DenyListing(locked);
        try
        {
            Assert.Equal(FolderPresence.There, FolderLook.Of(locked));
        }
        finally
        {
            Acl.RestoreListing(locked);
        }
    }

    [Fact]
    public void ALinkThatsThere_IsThere()
    {
        using var d = new TempDir();
        var target = d.Combine("elsewhere", "Trips");
        Directory.CreateDirectory(target);
        var link = d.Combine("Trips");
        Junction.Create(link, target);
        Assert.Equal(FolderPresence.There, FolderLook.Of(link));
        Assert.Equal(FolderPresence.There, FolderLook.Of(link + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void ALinkWhoseTargetWasDeleted_IsGone_AndSoIsAFolderBelowIt()
    {
        // Review round 7, D-1: a junction whose folder was deleted, on a drive that's there, is gone, as the indexer tells
        // it (its attributes say "a folder", but it won't list); so is a folder below it.
        using var d = new TempDir();
        var target = d.Combine("elsewhere", "Trips");
        Directory.CreateDirectory(target);
        var link = d.Combine("Trips");
        Junction.Create(link, target);
        Directory.Delete(target);

        Assert.Equal(FolderPresence.Gone, FolderLook.Of(link));
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(link + Path.DirectorySeparatorChar)); // Windows follows the link then
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(Path.Combine(link, "Paris")));
    }

    [Fact]
    public void ALinkWhoseFoldersLookFails_IsOutOfReach()
    {
        // Review round 8 (lens R): a junction whose folder's look fails (a share dropping a call) can't be told, though the
        // folder was deleted: the look says so, not gone.
        using var d = new TempDir();
        var target = d.Combine("elsewhere", "Trips");
        Directory.CreateDirectory(target);
        var link = d.Combine("Trips");
        Junction.Create(link, target);
        Directory.Delete(target);

        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(link, at =>
            at.Contains(@"\elsewhere", StringComparison.OrdinalIgnoreCase)
                ? throw new IOException("The semaphore timeout period has expired.")
                : File.GetAttributes(at)));
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(link)); // as it is, looked at
    }

    [Fact]
    public void ALinkToADriveThatsAway_IsOutOfReach_AndSoIsAFolderBelowIt()
    {
        // Review round 7, D-1: a junction to a drive that's unplugged is out of reach, not there.
        using var d = new TempDir();
        var card = d.Combine("card");
        Directory.CreateDirectory(Path.Combine(card, "Photos"));
        var link = d.Combine("Photos");
        var letter = Subst.CreateOnAFreeLetter(card);
        try
        {
            Junction.Create(link, letter + @"\Photos");
        }
        finally
        {
            Subst.Remove(letter); // the card goes
        }

        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(link));
        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(link + Path.DirectorySeparatorChar));
        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(Path.Combine(link, "Trips")));
    }

    [Fact]
    public void AnEmptyPath_IsOutOfReach() => Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(""));

    [Fact]
    public void AFolderGone_WhoseFolderAboveIsThere_IsGone()
    {
        using var d = new TempDir();
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(d.Combine("Trips")));
        Assert.Equal(FolderPresence.Gone, FolderLook.Of(d.Combine("Trips") + Path.DirectorySeparatorChar));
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
    public void AFailedLook_WhoseFolderAboveLists_IsOutOfReach()
    {
        // Review round 7, R N-1: a share's folder whose look fails for a moment ("the specified network name is no longer
        // available") while the share itself still lists: no verdict, not "gone", its verdict not climbed past. Windows reads a
        // path's attributes past a folder's deny, so a failed or refused look is made through the reader.
        using var d = new TempDir();
        var trips = d.Combine("Trips");
        Assert.Equal(FolderPresence.OutOfReach,
            FolderLook.Of(trips, Failing(trips, new IOException("The specified network name is no longer available."))));
    }

    [Fact]
    public void ARefusedLook_WhoseFolderAboveLists_IsOutOfReach()
    {
        using var d = new TempDir();
        var trips = d.Combine("Trips");
        Assert.Equal(FolderPresence.OutOfReach, FolderLook.Of(trips, Failing(trips, new UnauthorizedAccessException())));
    }

    // The real reader, except for one path, whose look fails as given.
    private static Func<string, FileAttributes> Failing(string path, Exception failure) => at =>
        string.Equals(at, path, StringComparison.OrdinalIgnoreCase) ? throw failure : File.GetAttributes(at);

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
