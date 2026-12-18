using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Quick view's mute and volume, kept for the next video and the next launch (0.9.1 batch, item 2: "Start muted the very
/// first time a video is played. After that, each video should start with the mute state and volume from the last video
/// the user Quick Viewed, saved across sessions"). A file that can't be read is "never played": muted.
/// </summary>
public class PlaybackPrefsStoreTests
{
    [Fact]
    public void TheDefault_IsMuted_AtHalfVolume() =>
        Assert.Equal(new PlaybackPrefs(Muted: true, Volume: 0.5), PlaybackPrefs.Default);

    [Fact]
    public void RoundTrips()
    {
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);

        new PlaybackPrefsStore(path).Save(new PlaybackPrefs(Muted: false, Volume: 0.8));

        Assert.Equal(new PlaybackPrefs(false, 0.8), new PlaybackPrefsStore(path).Load());
    }

    [Theory]
    [InlineData("{\"muted\": false, \"volume\": 0.3, \"loop\": true}", true)]
    [InlineData("{\"muted\": false, \"volume\": 0.3, \"Loop\": true}", true)]  // any case
    [InlineData("{\"muted\": false, \"volume\": 0.3}", false)]                   // missing: off (0.9.3 item 10)
    [InlineData("{\"muted\": false, \"volume\": 0.3, \"loop\": \"yes\"}", false)] // the wrong kind: off
    [InlineData("{\"muted\": false, \"volume\": 0.3, \"loop\": 1}", false)]
    public void Loop_IsReadLikeTheRest(string json, bool loop)
    {
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);
        File.WriteAllText(path, json);

        Assert.Equal(new PlaybackPrefs(false, 0.3, loop), new PlaybackPrefsStore(path).Load());
    }

    [Fact]
    public void Loop_RoundTrips_AndTheDefaultIsOff()
    {
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);
        Assert.False(PlaybackPrefs.Default.Loop);

        new PlaybackPrefsStore(path).Save(new PlaybackPrefs(Muted: true, Volume: 0.5, Loop: true));

        Assert.Equal(new PlaybackPrefs(true, 0.5, true), new PlaybackPrefsStore(path).Load());
        Assert.Contains("\"loop\":true", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyDotNetCantRead_LeavesTheRest()
    {
        // Review round 14, R-1 (0.9.1's code, a file the batch reads): JSON allows half a surrogate pair escaped in a key,
        // which .NET can't read: it threw out of the load as the window opened, so Aperture didn't start. It passes alone,
        // as in preferences.json (round 13, R F-2).
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);
        File.WriteAllText(path, """{"x\ud800": 1, "loop": true, "muted": false}""");

        var read = new PlaybackPrefsStore(path).Load();

        Assert.True(read.Loop);
        Assert.False(read.Muted);
    }

    [Fact]
    public void Missing_IsNeverPlayed()
    {
        using var dir = new TempDir();

        Assert.Equal(PlaybackPrefs.Default, new PlaybackPrefsStore(dir.Combine("none", PlaybackPrefsStore.FileName)).Load());
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("")]
    public void Corrupt_IsNeverPlayed(string text)
    {
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);
        File.WriteAllText(path, text);

        Assert.Equal(PlaybackPrefs.Default, new PlaybackPrefsStore(path).Load());
    }

    [Theory]
    [InlineData("{\"muted\": false}", false, 0.5)]          // what it has is kept; what it lacks is the default
    [InlineData("{\"volume\": 0.25}", true, 0.25)]
    [InlineData("{\"muted\": \"no\", \"volume\": \"loud\"}", true, 0.5)] // values of the wrong kind count as missing
    [InlineData("{\"Muted\": false, \"Volume\": 1}", false, 1.0)]        // any case
    [InlineData("{\"muted\": false, \"volume\": 7}", false, 1.0)]        // out of range: clamped
    [InlineData("{\"muted\": false, \"volume\": -2}", false, 0.0)]
    public void ItsValues_AreReadOneByOne(string json, bool muted, double volume)
    {
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);
        File.WriteAllText(path, json);

        Assert.Equal(new PlaybackPrefs(muted, volume), new PlaybackPrefsStore(path).Load());
    }

    [Fact]
    public void AFailedSave_KeepsTheOldFile_AndDoesNotThrow()
    {
        using var dir = new TempDir();
        var path = dir.Combine(PlaybackPrefsStore.FileName);
        var store = new PlaybackPrefsStore(path);
        store.Save(new PlaybackPrefs(false, 0.3));

        File.SetAttributes(path, FileAttributes.ReadOnly);
        try
        {
            store.Save(new PlaybackPrefs(true, 0.9));
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }

        Assert.Equal(new PlaybackPrefs(false, 0.3), store.Load());
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp")); // nothing left behind
    }

    [Fact]
    public void ASaveMakesItsFolder()
    {
        using var dir = new TempDir();
        var path = dir.Combine("Aperture Libraries", PlaybackPrefsStore.FileName);

        new PlaybackPrefsStore(path).Save(new PlaybackPrefs(false, 0.6));

        Assert.Equal(new PlaybackPrefs(false, 0.6), new PlaybackPrefsStore(path).Load());
    }

    [Fact]
    public void PathFor_IsBesideTheLibraryList_OrInThePinnedLibrary()
    {
        Assert.Equal(Path.Combine(@"C:\Libs", "playback.json"), PlaybackPrefsStore.PathFor(null, @"C:\Libs"));
        Assert.Equal(Path.Combine(@"D:\Pinned", "playback.json"), PlaybackPrefsStore.PathFor(@"D:\Pinned", @"C:\Libs"));
    }

    [Fact]
    public void InMemory_KeepsWhatItIsGiven_AndWritesNothing()
    {
        var store = PlaybackPrefsStore.InMemory();

        Assert.Equal(PlaybackPrefs.Default, store.Load());
        store.Save(new PlaybackPrefs(false, 0.7));
        Assert.Equal(new PlaybackPrefs(false, 0.7), store.Load());
        Assert.Null(store.FilePath);
    }
}
