using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class TrackCarryOverTests
{
    private static MediaStream Audio(int index, string language, string? title = null, string codec = "aac")
        => new() { Type = MediaStreamType.Audio, Index = index, Language = language, Title = title, Codec = codec };

    private static MediaStream Subtitle(int index, string? language, bool forced = false, string? title = null, string codec = "subrip", bool hearingImpaired = false)
        => new() { Type = MediaStreamType.Subtitle, Index = index, Language = language, IsForced = forced, Title = title, Codec = codec, IsHearingImpaired = hearingImpaired };

    // The reported case: forced track first (and the server's default), full track picked.
    private static readonly MediaStream[] Episode =
    [
        new() { Type = MediaStreamType.Video, Index = 0 },
        Audio(1, "eng"),
        Subtitle(2, "eng", forced: true, title: "English (Forced)"),
        Subtitle(3, "eng", title: "English (Full)")
    ];

    [Fact]
    public void TheFullTrackStaysPickedOverAForcedTrackListedFirst()
    {
        Assert.Equal(3, TrackCarryOver.PickSubtitle(3, Episode, Episode));
    }

    [Fact]
    public void TheForcedTrackStaysPickedToo()
    {
        Assert.Equal(2, TrackCarryOver.PickSubtitle(2, Episode, Episode));
    }

    [Fact]
    public void MatchesByMeaningNotByIndexWhenTheNextEpisodeIsLaidOutDifferently()
    {
        MediaStream[] next =
        [
            new() { Type = MediaStreamType.Video, Index = 0 },
            Audio(1, "eng"),
            Audio(2, "jpn"),
            Subtitle(3, "eng", title: "Full subtitles"),
            Subtitle(4, "eng", forced: true, title: "Signs"),
        ];

        Assert.Equal(3, TrackCarryOver.PickSubtitle(3, Episode, next));
        Assert.Equal(4, TrackCarryOver.PickSubtitle(2, Episode, next));
    }

    [Fact]
    public void SubtitlesOffStayOff()
    {
        Assert.Equal(-1, TrackCarryOver.PickSubtitle(-1, Episode, Episode));
    }

    [Fact]
    public void AnUnknownPreviousChoiceLeavesTheServerDefault()
    {
        Assert.Null(TrackCarryOver.PickSubtitle(null, Episode, Episode));
        Assert.Null(TrackCarryOver.PickSubtitle(9, Episode, Episode));
    }

    [Fact]
    public void NeverSwitchesToAnotherLanguage()
    {
        MediaStream[] next = [Subtitle(2, "dut", title: "English (Full)"), Subtitle(3, "ger")];
        Assert.Null(TrackCarryOver.PickSubtitle(3, Episode, next));
    }

    [Fact]
    public void HearingImpairedTracksAreToldApart()
    {
        MediaStream[] streams = [Subtitle(2, "eng"), Subtitle(3, "eng", hearingImpaired: true)];
        Assert.Equal(3, TrackCarryOver.PickSubtitle(3, streams, streams));
        Assert.Equal(2, TrackCarryOver.PickSubtitle(2, streams, streams));
    }

    [Fact]
    public void TheAudioLanguageIsKept()
    {
        MediaStream[] previous = [Audio(1, "jpn"), Audio(2, "eng")];
        MediaStream[] next = [Audio(1, "eng"), Audio(2, "jpn")];
        Assert.Equal(2, TrackCarryOver.PickAudio(1, previous, next));
        Assert.Null(TrackCarryOver.PickAudio(null, previous, next));
    }
}
