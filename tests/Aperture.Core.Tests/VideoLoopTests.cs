using System.ComponentModel;
using Aperture.App;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.3 items 9 and 10, in quick view's playback model. Item 9: a large play button at the centre of a playable video
/// that isn't playing (Paul: "During playback no pause button overlays the video"). Item 10: a repeat toggle, "remembered
/// app-wide": on, a video that reaches its end plays again from the start.
/// </summary>
public class VideoLoopTests
{
    private readonly List<FakeVideoPlayer> _players = [];
    private readonly PlaybackPrefsStore _store = PlaybackPrefsStore.InMemory();

    private VideoPlayback Playback() => new(_store, () =>
    {
        var player = new FakeVideoPlayer();
        _players.Add(player);
        return player;
    });

    // A video shown, opened (83 s long) and played.
    private VideoPlayback Playing(bool looping)
    {
        var playback = Playback();
        if (looping != playback.IsLooping)
            playback.ToggleLoop();
        playback.Show(@"C:\v\a.mp4");
        _players[^1].RaiseOpened();
        playback.Toggle();
        Assert.True(playback.IsPlaying);
        return playback;
    }

    [Fact]
    public void Looping_AnEndedVideo_PlaysAgainFromTheStart()
    {
        var playback = Playing(looping: true);
        var player = _players[^1];
        player.Calls.Clear();

        player.RaiseEnded();

        Assert.Equal(["rewind", "play"], player.Calls);
        Assert.True(playback.IsPlaying);
        Assert.Equal(0, playback.PositionSeconds);
        Assert.False(playback.ShowsPlayButton);
        // And again: every end starts it over.
        player.PlayTo(83);
        player.RaiseEnded();
        Assert.Equal(["rewind", "play", "rewind", "play"], player.Calls);
        Assert.True(playback.IsPlaying);
    }

    [Fact]
    public void NotLooping_StopsAtTheEnd()
    {
        var playback = Playing(looping: false);
        var player = _players[^1];
        player.Calls.Clear();

        player.RaiseEnded();

        Assert.Empty(player.Calls);
        Assert.False(playback.IsPlaying);
        Assert.Equal(83, playback.PositionSeconds);
        Assert.True(playback.ShowsPlayButton);
    }

    [Fact]
    public void TurnedOnAtTheEnd_TheNextPlayStartsOver_AndThenRepeats()
    {
        var playback = Playing(looping: false);
        var player = _players[^1];
        player.RaiseEnded();

        playback.ToggleLoop();
        Assert.False(playback.IsPlaying); // turning it on plays nothing by itself
        playback.Toggle();
        player.Calls.Clear();
        player.RaiseEnded();

        Assert.Equal(["rewind", "play"], player.Calls);
        Assert.True(playback.IsPlaying);
    }

    [Fact]
    public void AnEndAfterAPause_DoesntPlay()
    {
        // Paused in its last half second, the end it had reached is told after: repeat plays only a playing video.
        var playback = Playing(looping: true);
        var player = _players[^1];
        player.PlayTo(82.8);
        playback.Toggle();
        player.Calls.Clear();

        player.RaiseEnded();

        Assert.DoesNotContain("play", player.Calls);
        Assert.DoesNotContain("rewind", player.Calls);
        Assert.False(playback.IsPlaying);
    }

    [Fact]
    public void ASeekToTheEndWhilePlaying_PlaysAgain_AndThenGoesOnFromWhereItIs()
    {
        var playback = Playing(looping: true);
        var player = _players[^1];
        playback.Seek(83);
        player.RaiseEnded();
        Assert.True(playback.IsPlaying);
        player.PlayTo(5);
        playback.Tick();
        player.Calls.Clear();

        playback.Toggle(); // pause at 5 s
        playback.Toggle(); // play on

        Assert.Equal(["pause", "play"], player.Calls); // from 5 s: the end the seek reached isn't kept (no rewind)
        Assert.Equal(5, playback.PositionSeconds);
    }

    [Fact]
    public void AnEndFromAVideoLeft_DoesNothing()
    {
        var playback = Playing(looping: true);
        var left = _players[^1];
        playback.Show(@"C:\v\b.mp4");
        left.Calls.Clear();

        left.RaiseEnded();

        Assert.Empty(left.Calls);
        Assert.False(playback.IsPlaying); // b opened paused, and stays so
        Assert.DoesNotContain("play", _players[^1].Calls);
    }

    [Fact]
    public void AnEndToldAfterASeekBack_IsOldNews_EvenLooping()
    {
        var playback = Playing(looping: true);
        var player = _players[^1];
        playback.Seek(10);
        player.Calls.Clear();

        player.RaiseEndedAfterASeek(); // the end it reached before the seek, told late: it's at 10 s now

        Assert.Empty(player.Calls);
        Assert.True(playback.IsPlaying);
        Assert.Equal(10, playback.PositionSeconds);
    }

    [Fact]
    public void DraggedToTheEnd_ItDoesntStartOverUnderThePointer()
    {
        var playback = Playing(looping: true);
        var player = _players[^1];
        playback.BeginScrub();
        player.Calls.Clear();

        player.RaiseEnded();

        Assert.Empty(player.Calls); // held at the end while the thumb is held there
        Assert.False(playback.IsPlaying);
        playback.EndScrub();
    }

    [Fact]
    public void TheSetting_IsSavedAtOnce_AndReadNextTime()
    {
        var first = Playback();
        Assert.False(first.IsLooping); // off the first time
        Assert.False(_store.Load().Loop);

        first.ToggleLoop();

        Assert.True(first.IsLooping);
        Assert.True(_store.Load().Loop); // at once: no video shown, nothing left
        Assert.True(Playback().IsLooping); // another launch, another library: the same store
        first.ToggleLoopCommand.Execute(null);
        Assert.False(_store.Load().Loop);
    }

    [Fact]
    public void TheSound_AndTheRepeat_AreSavedTogether()
    {
        var playback = Playback();
        playback.ToggleLoop();
        playback.SetMuted(false);
        Assert.Equal(new PlaybackPrefs(Muted: false, Volume: 0.5, Loop: true), _store.Load());
        playback.Show(@"C:\v\a.mp4");
        playback.SetVolume(0.2);
        playback.Leave(); // the volume set while a video was shown is saved as it's left: the repeat kept with it
        Assert.Equal(new PlaybackPrefs(Muted: false, Volume: 0.2, Loop: true), _store.Load());
    }

    [Fact]
    public void ThePlayButton_ShowsUntilPlayed_AndWhenPausedOrEnded()
    {
        var playback = Playback();
        var raised = new List<string?>();
        playback.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        Assert.False(playback.ShowsPlayButton); // nothing shown

        playback.Show(@"C:\v\a.mp4");
        Assert.True(playback.ShowsPlayButton); // before it has opened: a click plays it once it has
        _players[^1].RaiseOpened();
        Assert.True(playback.ShowsPlayButton);

        raised.Clear();
        playback.Toggle();
        Assert.False(playback.ShowsPlayButton);
        Assert.Contains(nameof(VideoPlayback.ShowsPlayButton), raised);

        raised.Clear();
        playback.Toggle();
        Assert.True(playback.ShowsPlayButton);
        Assert.Contains(nameof(VideoPlayback.ShowsPlayButton), raised);

        playback.Toggle();
        raised.Clear();
        _players[^1].RaiseEnded();
        Assert.True(playback.ShowsPlayButton);
        Assert.Contains(nameof(VideoPlayback.ShowsPlayButton), raised);
    }

    [Fact]
    public void ThePlayButton_NeverForAFailedVideo_OrOnceLeft()
    {
        var playback = Playback();
        playback.Show(@"C:\v\a.mp4");
        var raised = new List<string?>();
        playback.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        _players[^1].RaiseFailed();
        Assert.False(playback.ShowsPlayButton);
        Assert.Contains(nameof(VideoPlayback.ShowsPlayButton), raised);

        playback.Show(@"C:\v\b.mp4");
        Assert.True(playback.ShowsPlayButton);
        raised.Clear();
        playback.Leave(); // a photo next, or quick view closed
        Assert.False(playback.ShowsPlayButton);
        Assert.Contains(nameof(VideoPlayback.ShowsPlayButton), raised);

        var cannot = new VideoPlayback(_store, () => throw new InvalidOperationException("no media player"));
        cannot.Show(@"C:\v\c.mp4");
        Assert.False(cannot.ShowsPlayButton);
    }

    [Fact]
    public void LoopChanges_AreRaised()
    {
        var playback = Playback();
        var raised = new List<string?>();
        ((INotifyPropertyChanged)playback).PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        playback.ToggleLoop();

        Assert.Contains(nameof(VideoPlayback.IsLooping), raised);
    }
}
