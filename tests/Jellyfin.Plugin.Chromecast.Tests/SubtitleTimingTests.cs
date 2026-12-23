using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Model.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class SubtitleTimingTests
{
    private const string Vtt = "WEBVTT\n\nRegion: id:subtitle\n\n00:00:01.000 --> 00:00:02.500 region:subtitle line:90%\nFirst\nline two\n\n00:59:59.900 --> 01:00:01.000\nSecond\n\n";

    private static readonly MediaStream[] Streams =
    [
        new() { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
        new() { Type = MediaStreamType.Audio, Index = 1, Codec = "aac" },
        new() { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip" },
        new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "PGSSUB" }
    ];

    [Fact]
    public void Later_MovesEveryCueAndKeepsTheRest()
        => Assert.Equal(
            "WEBVTT\n\nRegion: id:subtitle\n\n00:00:01.250 --> 00:00:02.750 region:subtitle line:90%\nFirst\nline two\n\n01:00:00.150 --> 01:00:01.250\nSecond\n\n",
            SubtitleTiming.Shift(Vtt, 250));

    [Fact]
    public void Earlier_ClampsACueThatStartsBeforeZero()
        => Assert.Contains("00:00:00.000 --> 00:00:01.000 region", SubtitleTiming.Shift(Vtt, -1500));

    [Fact]
    public void Earlier_DropsACueThatEndsBeforeZero()
    {
        var shifted = SubtitleTiming.Shift(Vtt, -3000);
        Assert.DoesNotContain("First", shifted);
        Assert.DoesNotContain("line two", shifted);
        Assert.Contains("00:59:56.900 --> 00:59:58.000\nSecond", shifted);
        Assert.StartsWith("WEBVTT\n", shifted);
    }

    [Fact]
    public void Shift_ReadsShortTimesAndWindowsLineEndings()
        => Assert.Equal("WEBVTT\n\n00:01:01.000 --> 00:01:02.000\nHi\n", SubtitleTiming.Shift("WEBVTT\r\n\r\n01:00.000 --> 01:01.000\r\nHi\r\n", 1000));

    [Fact]
    public void Zero_LeavesTheFileAlone() => Assert.Same(Vtt, SubtitleTiming.Shift(Vtt, 0));

    [Fact]
    public void Choices_AreOfferedForATextSubtitle_AndNameThemselves()
    {
        var titles = SubtitleTiming.AddChoices(Streams, 2, 0).Skip(4).Select(s => s.DisplayTitle);
        Assert.Equal(["Timing: 0.25 s later", "Timing: 0.25 s earlier", "Timing: 1 s later", "Timing: 1 s earlier"], titles);
    }

    [Fact]
    public void Choices_OfferTheWayBackOnceMoved_AndDoNotPileUp()
    {
        var once = SubtitleTiming.AddChoices(Streams, 2, 0);
        var moved = SubtitleTiming.AddChoices(once, 2, -1250);
        Assert.Equal(9, moved.Length);
        Assert.Equal("Timing: back to normal (now 1.25 s earlier)", moved[4].DisplayTitle);
        Assert.Equal(Streams, SubtitleTiming.AddChoices(moved, -1, 0));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(null)]
    public void Choices_AreNotOffered_ForImageSubtitlesOrNone(int? index)
        => Assert.Equal(Streams, SubtitleTiming.AddChoices(Streams, index, 0));

    [Fact]
    public void Apply_AddsUp_AndIgnoresOrdinaryTracks()
    {
        Assert.Equal(500, SubtitleTiming.Apply(SubtitleTiming.FirstChoiceIndex + 1, 250));
        Assert.Equal(-750, SubtitleTiming.Apply(SubtitleTiming.FirstChoiceIndex + 4, 250));
        Assert.Equal(0, SubtitleTiming.Apply(SubtitleTiming.FirstChoiceIndex, 250));
        Assert.Null(SubtitleTiming.Apply(2, 250));
        Assert.Null(SubtitleTiming.Apply(-1, 250));
        Assert.Null(SubtitleTiming.Apply(SubtitleTiming.FirstChoiceIndex + 5, 250));
    }

    [Fact]
    public void Remembered_ReplacesAndForgetsPerTrack()
    {
        var entries = SubtitleTiming.With([], "AB-CD", 2, 250);
        entries = SubtitleTiming.With(entries, "abcd", 3, 1000);
        entries = SubtitleTiming.With(entries, "abcd", 2, 500);
        Assert.Equal([(3, 1000), (2, 500)], entries.Select(e => (e.Index, e.OffsetMs)));
        Assert.Equal(3, Assert.Single(SubtitleTiming.With(entries, "ab-cd", 2, 0)).Index);
    }

    [Theory]
    [InlineData("/Videos/b565cf71-76b9-43ce-b165-fece9b26181f/b565cf7176b943ceb165fece9b26181f/Subtitles/12/0/Stream.vtt", 12)]
    [InlineData("/jellyfin/videos/a/b565cf7176b943ceb165fece9b26181f/subtitles/0/stream.vtt", 0)]
    public void Path_IsRecognized(string path, int index)
        => Assert.Equal(("b565cf7176b943ceb165fece9b26181f", index), SubtitleTimingFilter.ParsePath(path));

    [Theory]
    [InlineData("/Videos/a/b/Subtitles/1/0/Stream.srt")]
    [InlineData("/Videos/a/master.m3u8")]
    [InlineData("/web/Stream.vtt")]
    [InlineData(null)]
    public void OtherPaths_AreLeftAlone(string? path) => Assert.Null(SubtitleTimingFilter.ParsePath(path));

    [Theory]
    [InlineData("cast-token", "no-store")]
    [InlineData("someone-else", "")]
    public async Task Filter_OnlyTouchesTheReceiversRequests(string token, string cacheControl)
    {
        ReceiverReports.AddToken("cast-token", new ReceiverReports());
        var context = new DefaultHttpContext();
        var starting = new StartingFeature();
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseFeature>(starting);
        context.Request.Method = "GET";
        context.Request.Path = "/Videos/a/b/Subtitles/1/0/Stream.vtt";
        context.Request.QueryString = new QueryString("?ApiKey=" + token);
        var called = false;
        await new SubtitleTimingFilter(NullLogger<SubtitleTimingFilter>.Instance).InvokeAsync(context, () =>
        {
            called = true;
            return Task.CompletedTask;
        });
        await starting.StartAsync();
        Assert.True(called);
        Assert.Equal(cacheControl, context.Response.Headers.CacheControl.ToString());
    }

    private sealed class StartingFeature : Microsoft.AspNetCore.Http.Features.HttpResponseFeature
    {
        private System.Func<Task> _start = () => Task.CompletedTask;

        public override void OnStarting(System.Func<object, Task> callback, object state) => _start = () => callback(state);

        public Task StartAsync() => _start();
    }
}
