using System;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class SubtitlePrefetchTests
{
    private static readonly Guid A = Guid.NewGuid();
    private static readonly Guid B = Guid.NewGuid();
    private static readonly Guid C = Guid.NewGuid();
    private static readonly Guid D = Guid.NewGuid();

    [Fact]
    public void NextItemFollowsThePlayNowOrder()
    {
        var queue = new PlayQueue();
        queue.Reset(new[] { A, B, C });

        Assert.Equal(B, queue.NextAfter(A));
        Assert.Equal(C, queue.NextAfter(B));
        Assert.Null(queue.NextAfter(C));
        Assert.Null(queue.NextAfter(D));
    }

    [Fact]
    public void PlayNextGoesRightAfterTheCurrentItem()
    {
        var queue = new PlayQueue();
        queue.Reset(new[] { A, B });
        queue.InsertAfter(A, new[] { D });

        Assert.Equal(D, queue.NextAfter(A));
        Assert.Equal(B, queue.NextAfter(D));
    }

    [Fact]
    public void PlayLastGoesAtTheEnd()
    {
        var queue = new PlayQueue();
        queue.Reset(new[] { A });
        queue.Append(new[] { B });

        Assert.Equal(B, queue.NextAfter(A));
    }

    [Fact]
    public void ResetAndClearForgetTheOldQueue()
    {
        var queue = new PlayQueue();
        queue.Reset(new[] { A, B });
        queue.Reset(new[] { C });
        Assert.Null(queue.NextAfter(A));

        queue.Reset(new[] { A, B });
        queue.Clear();
        Assert.Null(queue.NextAfter(A));
    }

    [Theory]
    [InlineData("subrip", false, true, true)]
    [InlineData("ass", false, true, true)]
    [InlineData("subrip", true, true, false)] // a .srt next to the video is only converted, never extracted
    [InlineData("PGSSUB", false, true, false)] // image subtitles get burned in for the Chromecast
    [InlineData("subrip", false, false, false)]
    public void OnlyEmbeddedTextSubtitlesNeedExtraction(string codec, bool external, bool supportsExternalStream, bool expected)
    {
        var stream = new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Codec = codec,
            IsExternal = external,
            SupportsExternalStream = supportsExternalStream
        };

        Assert.Equal(expected, SubtitlePrefetcher.NeedsExtraction(stream));
    }

    [Fact]
    public void AudioIsNotASubtitle()
    {
        Assert.False(SubtitlePrefetcher.NeedsExtraction(new MediaStream { Type = MediaStreamType.Audio, Codec = "subrip", SupportsExternalStream = true }));
    }
}
