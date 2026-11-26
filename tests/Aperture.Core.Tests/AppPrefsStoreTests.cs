using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The app-wide preferences beside the library list (0.9.3 items 2 and 3): Move to's recent folders and whether Delete
/// asks first. Read leniently, as <see cref="PlaybackPrefsStore"/> is: what's there and sound is kept, the rest is the
/// default. One store per process holds the current preferences (every library's view reads and writes it).
/// </summary>
public class AppPrefsStoreTests
{
    private static readonly long T = new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc).Ticks;

    private static AppPrefs Load(string json)
    {
        using var dir = new TempDir();
        var path = dir.Combine(AppPrefsStore.FileName);
        File.WriteAllText(path, json);
        return new AppPrefsStore(path).Current;
    }

    [Fact]
    public void TheDefault_AsksBeforeDeleting_AndHasNoHistory()
    {
        Assert.True(AppPrefs.Default.AskBeforeDeleting);
        Assert.Empty(AppPrefs.Default.MoveDestinations);
    }

    [Fact]
    public void RoundTrips()
    {
        using var dir = new TempDir();
        var path = dir.Combine(AppPrefsStore.FileName);
        var prefs = new AppPrefs(false, [new MoveDestinationUse(@"C:\Trips", 3, T), new MoveDestinationUse(@"\\nas\photos\In", 1, T - 5)]);

        new AppPrefsStore(path).Update(_ => prefs);

        var read = new AppPrefsStore(path).Current;
        Assert.False(read.AskBeforeDeleting);
        Assert.Equal(prefs.MoveDestinations, read.MoveDestinations);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"askBeforeDeleting\": \"no\", \"moveDestinations\": {}}")]
    public void MissingOrCorrupt_IsTheDefault(string json)
    {
        var read = Load(json);
        Assert.True(read.AskBeforeDeleting);
        Assert.Empty(read.MoveDestinations);
        using var dir = new TempDir();
        Assert.Equal(AppPrefs.Default.AskBeforeDeleting, new AppPrefsStore(dir.Combine("none", AppPrefsStore.FileName)).Current.AskBeforeDeleting);
    }

    [Fact]
    public void OneBadEntry_DropsOnlyIt()
    {
        var read = Load($$"""
            {"AskBeforeDeleting": false, "moveDestinations": [
              {"path": "C:\\Good", "uses": 2, "lastUsed": {{T}}},
              {"path": 7, "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\NoUses", "lastUsed": {{T}}},
              {"path": "C:\\ZeroUses", "uses": 0, "lastUsed": {{T}}},
              {"path": "C:\\NoTime", "uses": 1},
              "C:\\NotAnObject",
              {"path": "", "uses": 1, "lastUsed": {{T}}},
              {"path": "C:\\Also good", "uses": 1, "lastUsed": {{T - 1}}}
            ]}
            """);

        Assert.False(read.AskBeforeDeleting); // any case
        Assert.Equal([@"C:\Good", @"C:\Also good"], read.MoveDestinations.Select(d => d.Path));
    }

    [Fact]
    public void AKeyOrAPathDotNetCantRead_IsDroppedAlone()
    {
        // Review round 13, R F-2: JSON allows half a surrogate pair escaped (\ud800), which .NET can't read as a string: as
        // a path or as a key, it threw out of the store at every read (every tile's menu, every delete). It's dropped as
        // any bad entry is; so is a path holding a character Windows doesn't allow in one (a NUL, say).
        var read = Load($$"""
            {"askBeforeDeleting": false, "x\ud800": 1, "moveDestinations": [
              {"path": "C:\\Good", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Trips\ud800", "uses": 2, "lastUsed": {{T}}},
              {"pa\ud800th": "C:\\Key", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\x\u0000y", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\a|b", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Also good", "uses": 1, "lastUsed": {{T - 1}}},
              {"path": "C:\\Sound", "uses": 1, "lastUsed": {{T - 2}}, "x\ud800": 1},
              {"path": "C:\\a<b", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\a*b", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Trips\\a?b", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\a\"b", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\ser|ver\\share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:\\Long", "uses": 1, "lastUsed": {{T - 3}}},
              {"path": "C:/Photos/Trips", "uses": 1, "lastUsed": {{T - 4}}},
              {"path": "\\\\se*ver\\share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\server\\sha?re\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\UNC\\se*ver\\share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\UNC\\server\\share\\Kept", "uses": 1, "lastUsed": {{T - 5}}},
              {"path": "\\\\.\\C:\\Dot", "uses": 1, "lastUsed": {{T - 6}}},
              {"path": "\\\\.\\UNC\\se*ver\\share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\.\\UNC\\server\\sha?re\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\??\\UNC\\se*ver\\share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\.\\UNC\\server\\share\\Kept", "uses": 1, "lastUsed": {{T - 7}}},
              {"path": "C:\\{{new string('a', 256)}}\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\{{new string('b', 255)}}", "uses": 1, "lastUsed": {{T - 8}}},
              {"path": "C:\\Trips.", "uses": 1000, "lastUsed": {{T}}},
              {"path": "C:\\Trips ", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Photos\\..\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Trips\\.", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:\\Trips.", "uses": 1, "lastUsed": {{T - 9}}},
              {"path": "\\\\?\\C:\\Photos\\..\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:\\Trips\\.", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:\\Photos\\.\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:\\Photos/Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\??\\C:\\Photos\\..\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\??\\C:\\Trips.", "uses": 1, "lastUsed": {{T - 10}}},
              {"path": "\\\\?\\C:\\Photos\\\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\??\\C:\\Photos\\\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:\\Trips\\", "uses": 1, "lastUsed": {{T - 11}}},
              {"path": "\\\\?\\C:\\\\Photos", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\UNC\\server\\share\\\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\UNC\\server\\\\share\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\.\\C:\\Trips.", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\.\\C:\\Photos/Trips", "uses": 1, "lastUsed": {{T - 12}}}
            ]}
            """);

        Assert.False(read.AskBeforeDeleting);
        // A sound entry with an extra key .NET can't read keeps what it can: that key passes alone, as at the top. A name
        // Windows doesn't allow (<, *, ?, ") is dropped (review round 14, R-3); a long path's \\?\ keeps its ?.
        // A path written with forward slashes is split on them too: kept (review round 15, R F-2).
        // A share's server and share names are names too: a * or ? in them is dropped (review round 15, D F3), however the
        // share is spelt (\\.\UNC\, \??\UNC\: review round 16, R F-1). A name longer than any volume takes (255) is dropped
        // (review round 16, R F-2). So is a path Windows reads as another (a trailing dot or space, a . or .. in it), which
        // Move to would refuse at every use, with no way to drop it (review round 17, D F-1). In the spellings Windows takes
        // as written (\\?\, \??\), a . or .. name or a / in a name is refused, not read as another: dropped too; a trailing
        // dot there is a name's own, kept (review round 18, D F-2); so is an empty name inside (a doubled separator), but
        // for a trailing separator (review round 19, R N-1). A \\.\ path is read, not taken as written: its trailing dot is
        // read as another (dropped), its / is a separator (kept).
        Assert.Equal([@"C:\Good", @"C:\Also good", @"C:\Sound", @"\\?\C:\Long", "C:/Photos/Trips", @"\\?\UNC\server\share\Kept", @"\\.\C:\Dot",
                @"\\.\UNC\server\share\Kept", @"C:\" + new string('b', 255), @"\\?\C:\Trips.", @"\??\C:\Trips.", @"\\?\C:\Trips",
                @"\\.\C:\Photos/Trips"],
            read.MoveDestinations.Select(d => d.Path));
    }

    [Fact]
    public void APathLongerThanWindowsTakes_IsDropped()
    {
        // Review round 14, D F2: past 32,767 characters Windows' path calls throw (the tile menu's labels read it, at every
        // right-click): it's dropped as it's read.
        var tooLong = @"C:\" + string.Join(@"\", Enumerable.Repeat(new string('a', 200), 170));
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            moveDestinations = new[]
            {
                new { path = tooLong, uses = 1, lastUsed = T },
                new { path = @"C:\Good", uses = 1, lastUsed = T - 1 },
            },
        });

        Assert.Equal([@"C:\Good"], Load(json).MoveDestinations.Select(d => d.Path));

        // At the length they throw at, dropped; one shorter, kept (review round 15). Each made of names a volume takes (none
        // over 255: review round 16).
        var at = PathOfLength(32_767, 'a');
        var under = PathOfLength(32_766, 'b');
        Assert.Equal(32_767, at.Length);
        Assert.Equal(32_766, under.Length);
        var edge = System.Text.Json.JsonSerializer.Serialize(new
        {
            moveDestinations = new[] { new { path = at, uses = 1, lastUsed = T }, new { path = under, uses = 1, lastUsed = T - 1 } },
        });
        Assert.Equal([under], Load(edge).MoveDestinations.Select(d => d.Path));
    }

    [Fact]
    public void APathDeeperThanTheLookClimbs_IsDropped()
    {
        // Review round 17, R F-1: a recent folder thousands of folders deep (a hand edit) passed every rule, and the look
        // at it climbed a level a call: minutes with Move to and Delete held, then a stack overflow past ~9,300 levels, at
        // every click. A path more than 1,000 folders deep is dropped as it's read (no picker gives one near it).
        string Deep(int levels, string sep = @"\") => @"C:" + sep + string.Join(sep, Enumerable.Repeat("a", levels));
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            moveDestinations = new[]
            {
                new { path = Deep(12_000), uses = 1, lastUsed = T },
                new { path = Deep(1_001), uses = 1, lastUsed = T },
                new { path = Deep(1_000), uses = 1, lastUsed = T - 1 },
                new { path = Deep(1_001, "/"), uses = 1, lastUsed = T },  // written with / (review round 18, R F-3)
                new { path = Deep(1_000, "/"), uses = 1, lastUsed = T - 2 },
                new { path = Deep(1_000, @"\\"), uses = 1, lastUsed = T - 3 }, // doubled separators: still 1,000 folders (review round 18, D F-3)
            },
        });

        Assert.Equal([Deep(1_000), Deep(1_000, "/"), Deep(1_000, @"\\")], Load(json).MoveDestinations.Select(d => d.Path));
    }

    // A path of exactly n characters on C:, its names 200 characters each but the last (at most 255).
    private static string PathOfLength(int n, char c)
    {
        var path = new System.Text.StringBuilder(@"C:\");
        while (n - path.Length > 255)
            path.Append(c, 200).Append('\\');
        path.Append(c, n - path.Length);
        return path.ToString();
    }

    [Fact]
    public void CaseTwinsUsedAsOftenAsCanBeCounted_AreOneFolder_AtTheMost()
    {
        // Review round 14, D F3: their uses summed are clamped at the most a count holds (unclamped, the sum overflowed
        // out of the load).
        var read = Load($$"""
            {"moveDestinations": [
              {"path": "C:\\Trips", "uses": 2147483647, "lastUsed": {{T}}},
              {"path": "c:\\trips", "uses": 2147483647, "lastUsed": {{T - 1}}}
            ]}
            """);

        Assert.Equal(int.MaxValue, Assert.Single(read.MoveDestinations).Uses);
    }

    [Fact]
    public void ATopLevelKeyDotNetCantRead_LeavesTheRest()
    {
        var read = Load("""{"\ud800": true, "askBeforeDeleting": false}""");
        Assert.False(read.AskBeforeDeleting);
    }

    [Theory]
    [InlineData("Photos")]
    [InlineData("C:Photos")]
    [InlineData(@"\Photos")]
    [InlineData(@"..\Photos")]
    public void ARelativePath_IsDropped(string path)
    {
        var json = "{\"moveDestinations\": [{\"path\": " + System.Text.Json.JsonSerializer.Serialize(path) + $", \"uses\": 1, \"lastUsed\": {T}}}]}}";
        Assert.Empty(Load(json).MoveDestinations);
    }

    [Fact]
    public void MoreThanTwentyOnDisk_KeepsTheNewest_AndCaseTwinsMerge()
    {
        var entries = Enumerable.Range(1, 25).Select(i => $"{{\"path\": \"C:\\\\F{i}\", \"uses\": 1, \"lastUsed\": {T + i}}}")
            .Append($"{{\"path\": \"c:\\\\f25\", \"uses\": 4, \"lastUsed\": {T}}}");

        var read = Load("{\"moveDestinations\": [" + string.Join(",", entries) + "]}");

        Assert.Equal(20, read.MoveDestinations.Count);
        Assert.DoesNotContain(read.MoveDestinations, d => d.Path is @"C:\F1" or @"C:\F5");
        var f25 = Assert.Single(read.MoveDestinations, d => string.Equals(d.Path, @"C:\F25", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((5, T + 25), (f25.Uses, f25.LastUsedTicks)); // its uses summed, its latest use kept
    }

    [Fact]
    public void ASaveThatFails_KeepsTheSessionsValue_AndTheFileAsItWas()
    {
        using var dir = new TempDir();
        var path = dir.Combine(AppPrefsStore.FileName);
        File.WriteAllText(path, "{\"askBeforeDeleting\": true}");
        var store = new AppPrefsStore(path);
        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            store.Update(p => p with { AskBeforeDeleting = false });

            Assert.False(store.Current.AskBeforeDeleting); // the session has it
            Assert.Equal("{\"askBeforeDeleting\": true}", File.ReadAllText(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Fact]
    public void InMemory_WritesNoFile_AndKeepsWhatItIsGiven()
    {
        var store = AppPrefsStore.InMemory();
        store.Update(p => p with { AskBeforeDeleting = false });

        Assert.Null(store.FilePath);
        Assert.False(store.Current.AskBeforeDeleting);
    }

    [Fact]
    public void PathFor_IsBesideTheLibraryList_OrInThePinnedLibrary()
    {
        Assert.Equal(Path.Combine(@"C:\L", AppPrefsStore.FileName), AppPrefsStore.PathFor(null, @"C:\L"));
        Assert.Equal(Path.Combine(@"D:\Pinned", AppPrefsStore.FileName), AppPrefsStore.PathFor(@"D:\Pinned", @"C:\L"));
    }
}
