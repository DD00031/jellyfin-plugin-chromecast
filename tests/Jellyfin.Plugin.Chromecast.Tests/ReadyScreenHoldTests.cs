using System;
using System.Collections.Generic;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class ReadyScreenHoldTests
{
    private static readonly DateTime Now = new(2026, 12, 19, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void NothingToEndWithoutAHold()
    {
        var hold = new ReadyScreenHold();
        hold.PlaybackStarted(Now);
        Assert.False(hold.TryExpire(Now.AddHours(1)));
        Assert.False(hold.End());
    }

    [Fact]
    public void EndsAMomentAfterPlaybackStartsAndOnlyOnce()
    {
        var hold = new ReadyScreenHold();
        hold.Begin(Now);
        Assert.False(hold.TryExpire(Now.AddSeconds(20)));

        var started = Now.AddSeconds(20);
        hold.PlaybackStarted(started);
        Assert.False(hold.TryExpire(started + ReadyScreenHold.AfterStart - TimeSpan.FromSeconds(1)));
        Assert.True(hold.TryExpire(started + ReadyScreenHold.AfterStart));
        Assert.False(hold.TryExpire(started + ReadyScreenHold.AfterStart));
    }

    [Fact]
    public void FurtherStartReportsDoNotExtendIt()
    {
        var hold = new ReadyScreenHold();
        hold.Begin(Now);
        hold.PlaybackStarted(Now);
        hold.PlaybackStarted(Now.AddSeconds(5)); // after buffering
        Assert.True(hold.TryExpire(Now + ReadyScreenHold.AfterStart));
    }

    [Fact]
    public void ASecondSwitchStartsOver()
    {
        var hold = new ReadyScreenHold();
        hold.Begin(Now);
        hold.PlaybackStarted(Now);
        hold.Begin(Now.AddSeconds(5));
        Assert.False(hold.TryExpire(Now + ReadyScreenHold.AfterStart));
    }

    [Fact]
    public void EndsByItselfWhenPlaybackNeverStarts()
    {
        var hold = new ReadyScreenHold();
        hold.Begin(Now);
        Assert.True(hold.TryExpire(Now + ReadyScreenHold.Limit));
    }

    [Theory]
    [InlineData(null, 2, false)]
    [InlineData(2, -1, false)]
    [InlineData(2, 3, true)]
    [InlineData(3, 2, true)]
    [InlineData(3, -1, true)]
    public void OnlyImageSubtitlesReloadTheStream(int? from, int to, bool expected)
    {
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Audio, Codec = "aac", Index = 1 },
            new() { Type = MediaStreamType.Subtitle, Codec = "subrip", Index = 2 },
            new() { Type = MediaStreamType.Subtitle, Codec = "PGSSUB", Index = 3 }
        };

        Assert.Equal(expected, ChromecastSessionController.SubtitleChangeReloads(from, to, streams));
    }
}
