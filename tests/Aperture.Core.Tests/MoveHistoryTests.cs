using Aperture.Core.Library;
using Aperture.Core.Settings;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.3 item 2 (Paul: "once the user has moved something at least once, "Move to..." should offer frequent and recent
/// destination folders first as one-click options"): the history's rules, pure.
/// </summary>
public class MoveHistoryTests
{
    private static readonly long T0 = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc).Ticks;

    private static long At(int minutes) => T0 + TimeSpan.FromMinutes(minutes).Ticks;

    private static IReadOnlyList<MoveDestinationUse> Used(params (string Path, int Uses, int Minute)[] uses) =>
        [.. uses.Select(u => new MoveDestinationUse(u.Path, u.Uses, At(u.Minute)))];

    [Fact]
    public void NoHistory_NoChoices() => Assert.Empty(MoveHistory.Choices([], exclude: null));

    [Fact]
    public void Choices_FiveRecent_ThenThreeFrequent()
    {
        var history = Used(
            (@"C:\R1", 1, 10), (@"C:\R2", 1, 9), (@"C:\R3", 1, 8), (@"C:\R4", 1, 7), (@"C:\R5", 1, 6),
            (@"C:\Old1", 2, 1), (@"C:\Old2", 9, 2), (@"C:\Old3", 9, 3), (@"C:\Old4", 4, 4), (@"C:\Old5", 1, 5));

        Assert.Equal(
            [@"C:\R1", @"C:\R2", @"C:\R3", @"C:\R4", @"C:\R5", @"C:\Old3", @"C:\Old2", @"C:\Old4"], // ties: most recent first
            MoveHistory.Choices(history, exclude: null));
    }

    [Fact]
    public void AFrequentFolderAmongTheRecent_IsListedOnce()
    {
        var history = Used((@"C:\A", 7, 10), (@"C:\B", 1, 9), (@"C:\C", 3, 1));

        Assert.Equal([@"C:\A", @"C:\B", @"C:\C"], MoveHistory.Choices(history, exclude: null));
    }

    [Fact]
    public void TheFolderTheFilesAreIn_IsntOffered()
    {
        var history = Used((@"C:\A", 1, 10), (@"C:\B", 5, 9));

        Assert.Equal([@"C:\B"], MoveHistory.Choices(history, exclude: @"c:\a\"));
    }

    [Fact]
    public void AFolderUsedAgain_MovesToTheTop_AndCountsAUse()
    {
        var history = MoveHistory.Record(Used((@"C:\A", 1, 1), (@"C:\B", 4, 2)), @"C:\A", At(3));

        Assert.Equal([@"C:\A", @"C:\B"], MoveHistory.Choices(history, exclude: null));
        Assert.Equal(new MoveDestinationUse(@"C:\A", 2, At(3)), history.Single(h => h.Path == @"C:\A"));
    }

    [Fact]
    public void CaseOnly_IsOneFolder_KeptInItsLatestSpelling()
    {
        var history = MoveHistory.Record(Used((@"C:\Trips", 2, 1)), @"c:\trips\", At(5));

        var one = Assert.Single(history);
        Assert.Equal((@"c:\trips", 3, At(5)), (one.Path, one.Uses, one.LastUsedTicks));
    }

    [Fact]
    public void CappedAtTwenty_LeastRecentDropped()
    {
        var history = Used([.. Enumerable.Range(1, 20).Select(i => ($@"C:\F{i}", 50, i))]);

        history = MoveHistory.Record(history, @"C:\New", At(100));

        Assert.Equal(MoveHistory.Capacity, history.Count);
        Assert.Equal(20, MoveHistory.Capacity);
        Assert.DoesNotContain(history, h => h.Path == @"C:\F1"); // the least recent, however often used
        Assert.Contains(history, h => h.Path == @"C:\New");
    }

    [Fact]
    public void Drop_RemovesTheFolder_InAnyCase()
    {
        var history = MoveHistory.Drop(Used((@"C:\A", 1, 1), (@"C:\B", 1, 2)), @"c:\A");

        Assert.Equal([@"C:\B"], history.Select(h => h.Path));
        Assert.Same(history, MoveHistory.Drop(history, @"C:\Elsewhere")); // nothing to drop: the same list
    }

    [Fact]
    public void AFolderGivenWithThePrefix_IsTheFolderWithoutIt()
    {
        // Review rounds 26–27 (R-4): a folder of a library folder kept with \\?\ is recorded, dropped (found gone) and left out
        // (the files are in it) as the folder without the prefix, the form the load keeps.
        var recorded = MoveHistory.Record([], @"\\?\C:\Photos\Trips", 5);
        var dropped = MoveHistory.Drop(Used((@"C:\Photos\Trips", 1, 1), (@"C:\B", 1, 2)), @"\\?\C:\Photos\Trips");
        var offered = MoveHistory.Choices(Used((@"C:\Photos\Trips", 1, 1), (@"C:\B", 1, 2)), @"\\?\C:\Photos\Trips");

        Assert.Equal([@"C:\Photos\Trips"], recorded.Select(h => h.Path));
        Assert.Equal([@"C:\B"], dropped.Select(h => h.Path));
        Assert.Equal([@"C:\B"], offered);
    }
}
