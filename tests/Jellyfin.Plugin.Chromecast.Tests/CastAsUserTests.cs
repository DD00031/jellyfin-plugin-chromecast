using System;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class CastAsUserTests
{
    private static SessionInfo NewSession() => new(null!, NullLogger.Instance) { PlayState = new PlayerStateInfo() };

    [Theory]
    [InlineData(null, 0, 500, false, 500)] // Play: continue where they were
    [InlineData(0L, 300, 500, false, 500)]
    [InlineData(300L, 300, 500, false, 500)] // Resume: my position means nothing for them
    [InlineData(300L, 300, 0, false, 0)] // ... and they haven't started it
    [InlineData(700L, 300, 500, false, 700)] // a chapter
    [InlineData(300L, 300, 500, true, 300)] // moving over what's playing here
    public void StartPosition(long? requested, long own, long theirs, bool transfer, long expected)
        => Assert.Equal(expected, CastAsUserController.ResolveStartPosition(requested, own, theirs, transfer));

    [Fact]
    public void Mirror_CopiesPlayback_WithoutSharingState()
    {
        var source = NewSession();
        var target = NewSession();
        source.NowPlayingItem = new BaseItemDto { Name = "Movie" };
        source.PlayState.PositionTicks = 42;
        source.PlayState.SubtitleStreamIndex = 2;

        CastAsUserController.Mirror(source, target);

        Assert.Same(source.NowPlayingItem, target.NowPlayingItem);
        Assert.Equal(42, target.PlayState.PositionTicks);
        Assert.Equal(2, target.PlayState.SubtitleStreamIndex);
        Assert.NotSame(source.PlayState, target.PlayState);
        Assert.Null(target.LastPausedDate);
        Assert.True(DateTime.UtcNow - target.LastPlaybackCheckIn < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void Mirror_APausedSessionAlwaysHasAPauseDate()
    {
        var source = NewSession();
        var target = NewSession();
        source.NowPlayingItem = new BaseItemDto();
        source.PlayState.IsPaused = true;

        CastAsUserController.Mirror(source, target);
        Assert.True(target.PlayState.IsPaused);
        Assert.NotNull(target.LastPausedDate);

        source.PlayState.IsPaused = false;
        CastAsUserController.Mirror(source, target);
        Assert.False(target.PlayState.IsPaused);
        Assert.Null(target.LastPausedDate);
    }

    [Fact]
    public void Mirror_NothingPlaying_ClearsIt()
    {
        var source = NewSession();
        var target = NewSession();
        source.NowPlayingItem = new BaseItemDto();
        source.PlayState.PositionTicks = 42;
        CastAsUserController.Mirror(source, target);

        CastAsUserController.Mirror(null, target);
        Assert.Null(target.NowPlayingItem);
        Assert.Null(target.PlayState.PositionTicks);
    }
}
