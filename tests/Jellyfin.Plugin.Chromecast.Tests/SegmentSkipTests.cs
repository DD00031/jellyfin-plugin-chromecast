using System;
using System.Linq;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Model.MediaSegments;
using Xunit;

namespace Jellyfin.Plugin.Chromecast.Tests;

public class SegmentSkipTests
{
    private static readonly Guid Episode = Guid.NewGuid();

    private static long S(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    private static MediaSegmentDto Segment(MediaSegmentType type, double start, double end)
        => new() { Id = Guid.NewGuid(), Type = type, StartTicks = S(start), EndTicks = S(end) };

    private static SegmentSkip Playing(double length, params MediaSegmentDto[] segments)
    {
        var skip = new SegmentSkip();
        Assert.True(skip.Start(Episode));
        skip.Load(Episode, S(length), segments);
        return skip;
    }

    private static SegmentSkipAction? Check(SegmentSkip skip, double at, bool intros = true, bool credits = true, bool hasNext = true)
        => skip.Check(Episode, S(at), intros, credits, hasNext);

    [Fact]
    public void Intro_IsSkippedToItsEndOnce()
    {
        var skip = Playing(1200, Segment(MediaSegmentType.Intro, 30, 90));
        Assert.Null(Check(skip, 29));
        Assert.Equal(new SegmentSkipAction(false, S(90)), Check(skip, 30.5));

        // The next reports still come from inside it, and later the user goes back into it.
        Assert.Null(Check(skip, 31.5));
        Assert.Null(Check(skip, 80));
    }

    [Fact]
    public void Credits_GoToTheNextItem()
    {
        var skip = Playing(1200, Segment(MediaSegmentType.Outro, 1140, 1198));
        Assert.Equal(new SegmentSkipAction(true, null), Check(skip, 1140));
        Assert.Null(Check(skip, 1141));
    }

    [Fact]
    public void Credits_WithASceneAfterThem_GoToThatScene()
        => Assert.Equal(new SegmentSkipAction(true, S(1100)), Check(Playing(1200, Segment(MediaSegmentType.Outro, 1040, 1100)), 1041, hasNext: false));

    [Fact]
    public void Credits_OfTheLastItem_Play_UntilSomethingIsQueued()
    {
        var skip = Playing(1200, Segment(MediaSegmentType.Outro, 1140, 1200));
        Assert.Null(Check(skip, 1141, hasNext: false));
        Assert.NotNull(Check(skip, 1142, hasNext: true));
    }

    [Theory]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, true)]
    [InlineData(false, false, false, false)]
    public void EachKind_HasItsOwnSetting(bool intros, bool credits, bool introSkipped, bool creditsSkipped)
    {
        var skip = Playing(1200, Segment(MediaSegmentType.Intro, 30, 90), Segment(MediaSegmentType.Outro, 1140, 1200));
        Assert.Equal(introSkipped, Check(skip, 31, intros, credits) is not null);
        Assert.Equal(creditsSkipped, Check(skip, 1141, intros, credits) is not null);
    }

    [Fact]
    public void OtherSegments_AreLeftAlone()
    {
        foreach (var type in Enum.GetValues<MediaSegmentType>().Except([MediaSegmentType.Intro, MediaSegmentType.Outro]))
        {
            Assert.Null(Check(Playing(1200, Segment(type, 30, 90)), 31));
        }
    }

    [Fact]
    public void SeekingIntoASegment_PlaysIt_ButSeekingBeforeItDoesNot()
    {
        var skip = Playing(1200, Segment(MediaSegmentType.Intro, 30, 90), Segment(MediaSegmentType.Outro, 1140, 1200));
        skip.Seeking(S(1150));
        Assert.Null(Check(skip, 1151));

        skip.Seeking(S(0));
        Assert.NotNull(Check(skip, 31));
    }

    [Theory]
    [InlineData(30, 32, 30)] // Too short to bother with.
    [InlineData(30, 90, 89.5)] // Almost over, for example when resuming there.
    public void PointlessSkips_AreNotMade(double start, double end, double at)
        => Assert.Null(Check(Playing(1200, Segment(MediaSegmentType.Intro, start, end)), at));

    [Fact]
    public void AnIntroAtTheVeryStart_IsSkipped()
        => Assert.NotNull(Check(Playing(1200, Segment(MediaSegmentType.Intro, 0, 60)), 0));

    [Fact]
    public void ReportsOfAnotherItem_AndLateSegments_AreIgnored()
    {
        var skip = Playing(1200, Segment(MediaSegmentType.Outro, 1140, 1200));
        var next = Guid.NewGuid();
        Assert.True(skip.Start(next));
        skip.Load(Episode, S(1200), [Segment(MediaSegmentType.Intro, 0, 60)]);

        Assert.Null(skip.Check(Episode, S(1141), true, true, true));
        Assert.Null(skip.Check(next, S(10), true, true, true));
    }

    [Fact]
    public void AReloadedStream_KeepsWhatWasSkipped_ButPlayingItAgainDoesNot()
    {
        var intro = Segment(MediaSegmentType.Intro, 30, 90);
        var skip = Playing(1200, intro);
        Assert.NotNull(Check(skip, 31));
        Assert.False(skip.Start(Episode));
        Assert.Null(Check(skip, 40));

        skip.Clear();
        Assert.True(skip.Start(Episode));
        skip.Load(Episode, S(1200), [intro]);
        Assert.NotNull(Check(skip, 31));
    }
}
