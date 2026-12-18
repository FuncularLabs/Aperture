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

    [ShortNamesFact]
    public void TheLoad_KeepsAFolderInShortNamesAsWritten_NeverReadingTheDisk()
    {
        // Review round 38, D N-2 (R5: "the load reads it all as text, never on disk (it runs as the window opens)"; lens D's
        // probe): Windows' read of a path with a ~ in it reads the disk, and a share's server for one on a share (42 s with
        // the NAS away: review round 18, R F-1). A folder that's there, written in its short names: kept as written, not as
        // the disk names it.
        using var dir = new TempDir();
        var longOne = Path.Combine(Path.GetFullPath(dir.Path), "A long folder name 2019", "Trips of the year");
        Directory.CreateDirectory(longOne);
        var shortOne = ShortPath.Of(longOne);
        Assert.Contains('~', shortOne);

        var read = Load(System.Text.Json.JsonSerializer.Serialize(new { moveDestinations = new[] { new { path = shortOne, uses = 1, lastUsed = T } } }));

        Assert.Equal([shortOne], read.MoveDestinations.Select(d => d.Path));
    }

    [Fact]
    public void EverySpellingTheLoadKeeps_OfAFolderThatsThere_IsFoundThere()
    {
        // Review round 20, lens D's house test: spellings of a folder that's there (every prefix, / for \, a doubled
        // separator, a . or .., a trailing separator, dot or space, the root without its separator): whatever the load
        // keeps reads as there, never "can't be reached" for good. Rounds 13–20 found one such spelling a round.
        using var dir = new TempDir();
        var real = Path.GetFullPath(dir.Combine("Photos", "Trips"));
        Directory.CreateDirectory(real);
        var kept = new List<string>();
        foreach (var spelling in Spellings(real).Distinct())
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new { moveDestinations = new[] { new { path = spelling, uses = 1, lastUsed = T } } });
            kept.AddRange(Load(json).MoveDestinations.Select(d => d.Path));
        }

        Assert.Contains(real, kept);
        Assert.All(kept, p => Assert.Equal(Aperture.Core.Library.FolderPresence.There, Aperture.Core.Library.FolderLook.Of(p)));
    }

    private static IEnumerable<string> Spellings(string real)
    {
        var drive = real[..2]; // "C:"
        var rest = real[3..];  // below the drive's root
        string[] bodies =
        [
            drive + @"\" + rest,
            drive + "/" + rest.Replace('\\', '/'),
            drive + @"\" + rest.Replace(@"\Photos\", @"\Photos\\", StringComparison.Ordinal),
            drive + @"\\" + rest,
            drive + @"\" + rest + @"\",
            drive + @"\" + rest + @"\\",
            drive + @"\" + rest.Replace(@"\Trips", @"\.\Trips", StringComparison.Ordinal),
            drive + @"\" + rest.Replace(@"\Trips", @"\Trips\..\Trips", StringComparison.Ordinal),
            drive + @"\" + rest + ".",
            drive + @"\" + rest + " ",
            drive + rest,
        ];
        string[] prefixes = ["", @"\\?\", @"\\.\", @"\??\", "//?/", "//./", @"\\?\GLOBALROOT\"];
        foreach (var prefix in prefixes)
            foreach (var body in bodies)
                yield return prefix + body;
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

    [Fact]
    public void WhatAMoveRecords_IsKept_AcrossALaunch()
    {
        // Review round 20: the load keeps only the form Aperture writes a recent folder in; what a move records (the folder
        // picked, as Windows reads it: GetFullPath, with the history's trim) must always be that form, a drive's and a
        // share's, roots and all, or a launch would lose it.
        using var dir = new TempDir();
        var path = dir.Combine(AppPrefsStore.FileName);
        // Names Windows keeps as written before the last (review round 21, R N-1: a NAS folder "Trips " made on a Mac). No ~
        // in a share's row: Windows' read of one asks the server for its long name (review round 21, R N-5).
        string[] picked =
        [
            dir.Combine("Trips 2025", "Paris"), dir.Path, @"D:\", @"\\nas\photos", @"\\nas\photos\Trips 2024\Rome",
            dir.Combine("Trips ", "Rome"), dir.Combine("Trips..", "Rome"), dir.Combine("Trips . ", "Rome"), @"\\nas.\photos\Trips",
        ];
        var store = new AppPrefsStore(path);
        var now = T;
        foreach (var folder in picked)
            store.Update(p => p with { MoveDestinations = Aperture.Core.Library.MoveHistory.Record(p.MoveDestinations, Path.GetFullPath(folder), now++) });

        var read = new AppPrefsStore(path).Current;

        Assert.Equal(picked.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).Reverse(),
            read.MoveDestinations.Select(d => d.Path));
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
              {"path": "\\\\.\\C:\\Photos/Trips", "uses": 1, "lastUsed": {{T - 12}}},
              {"path": "\\\\?\\UNC\\server/share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\UNC\\\\server\\share\\x", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:/Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\nas", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\nas\\", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\\\nas\\photos\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\?\\C:", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\.\\C:", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Photos\\\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "1:\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "D:\\", "uses": 1, "lastUsed": {{T - 13}}},
              {"path": "\\\\nas\\photos", "uses": 1, "lastUsed": {{T - 14}}},
              {"path": "\\\\nas\\photos\\Trips 2025", "uses": 1, "lastUsed": {{T - 15}}},
              {"path": "é:\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Trips.\\Rome", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Trips ..\\Rome", "uses": 1, "lastUsed": {{T - 16}}},
              {"path": "C:\\Trips .\\Rome", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\Trips...\\Rome", "uses": 1, "lastUsed": {{T - 17}}},
              {"path": "C:\\Trips \\Rome", "uses": 1, "lastUsed": {{T - 18}}},
              {"path": "C:\\.\\Rome", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:\\..\\Rome", "uses": 2, "lastUsed": {{T}}},
              {"path": "C:", "uses": 2, "lastUsed": {{T}}},
              {"path": "C", "uses": 2, "lastUsed": {{T}}},
              {"path": ":\\", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\nas.\\photos.\\Trips", "uses": 1, "lastUsed": {{T - 19}}},
              {"path": "\\\\nas\\..\\Trips", "uses": 2, "lastUsed": {{T}}},
              {"path": "\\\\nas\\photos.", "uses": 2, "lastUsed": {{T}}}
            ]}
            """);

        Assert.False(read.AskBeforeDeleting);
        // A sound entry with an extra key .NET can't read keeps what it can: that key passes alone, as at the top. Kept, of
        // the paths: only the form Aperture writes a recent folder in (R5; review round 20): a drive's path or a share's,
        // backslashes alone, each name one Windows takes as written (not empty, no character it doesn't allow, at most 255;
        // the last not ending in a dot or a space; none . or ..; one below the root not ending in one dot after anything but
        // a dot, the one dot Windows reads away there, though not from a server's or share's: review round 21, R N-1;
        // "\\nas.\" is a server's full name). Every other spelling is dropped as it's read:
        // \\?\, \\.\, \??\ (however their roots are spelt), a /, a doubled separator, a . or .., a server with no share, a
        // drive with no root folder, a drive's letter that isn't one (rounds 13–21 found Windows refusing one after another,
        // kept and read "can't be reached" for good).
        Assert.Equal([@"C:\Good", @"C:\Also good", @"C:\Sound", @"C:\" + new string('b', 255), @"D:\", @"\\nas\photos",
                @"\\nas\photos\Trips 2025", @"C:\Trips ..\Rome", @"C:\Trips...\Rome", @"C:\Trips \Rome", @"\\nas.\photos.\Trips"],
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

        // At the bound, dropped; one shorter, kept (review round 15). Each made of names a volume takes (none over 255: review
        // round 16). The bound is 32,000 for every path, well short of Windows' 32,767: lens R, round 21, measured a share's
        // path of 32,751 to 32,760 characters out of reach (N-2), and no picker gives a path near it.
        var at = PathOfLength(32_000, 'a');
        var under = PathOfLength(31_999, 'b');
        var share = PathOfLength(32_751, 'c', @"\\nas\photos\");
        var shareAt = PathOfLength(32_000, 'd', @"\\nas\photos\");
        var shareUnder = PathOfLength(31_999, 'e', @"\\nas\photos\");
        Assert.Equal(32_000, at.Length);
        Assert.Equal(31_999, under.Length);
        Assert.Equal(32_751, share.Length);
        Assert.Equal(32_000, shareAt.Length);
        Assert.Equal(31_999, shareUnder.Length);
        var edge = System.Text.Json.JsonSerializer.Serialize(new
        {
            moveDestinations = new[]
            {
                new { path = at, uses = 1, lastUsed = T }, new { path = under, uses = 1, lastUsed = T - 1 },
                new { path = share, uses = 1, lastUsed = T - 2 }, new { path = shareAt, uses = 1, lastUsed = T - 3 },
                new { path = shareUnder, uses = 1, lastUsed = T - 4 },
            },
        });
        Assert.Equal([under, shareUnder], Load(edge).MoveDestinations.Select(d => d.Path));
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
                new { path = Deep(1_001, "/"), uses = 1, lastUsed = T },  // written with /, or doubled: not the form Aperture
                new { path = Deep(1_000, "/"), uses = 1, lastUsed = T - 2 }, // writes, so dropped however deep (review round 20)
                new { path = Deep(1_000, @"\\"), uses = 1, lastUsed = T - 3 },
                new { path = @"\\nas\photos\" + string.Join(@"\", Enumerable.Repeat("a", 1_000)), uses = 1, lastUsed = T - 4 }, // a share's: 1,000 below it
                new { path = @"\\nas\photos\" + string.Join(@"\", Enumerable.Repeat("a", 1_001)), uses = 1, lastUsed = T },
            },
        });

        Assert.Equal([Deep(1_000), @"\\nas\photos\" + string.Join(@"\", Enumerable.Repeat("a", 1_000))], Load(json).MoveDestinations.Select(d => d.Path));
    }

    // A path of exactly n characters below root (C:\ unless given), its names 200 characters each but the last (at most 255).
    private static string PathOfLength(int n, char c, string root = @"C:\")
    {
        var path = new System.Text.StringBuilder(root);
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
