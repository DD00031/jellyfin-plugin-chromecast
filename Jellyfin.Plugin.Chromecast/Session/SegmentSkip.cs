using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Model.MediaSegments;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Decides when to skip an intro or the credits of the item that is playing. The times come from
/// Jellyfin's media segments, which plugins such as Intro Skipper fill in. Every segment is skipped
/// at most once per playback, so going back into an intro plays it.
/// </summary>
internal sealed class SegmentSkip
{
    /// <summary>Not worth interrupting playback for.</summary>
    private static readonly long MinimumTicks = TimeSpan.FromSeconds(3).Ticks;

    /// <summary>With more than this left after the credits there is still something to watch.</summary>
    private static readonly long SceneAfterCreditsTicks = TimeSpan.FromSeconds(15).Ticks;

    private readonly object _lock = new();
    private readonly HashSet<MediaSegmentDto> _done = new();
    private Guid _itemId;
    private long _runTimeTicks;
    private IReadOnlyList<MediaSegmentDto> _segments = [];

    /// <summary>
    /// An item started playing. Only from then on do its reported positions mean anything: while
    /// it loads, the receiver reports a position near 0 even when it resumes somewhere else.
    /// </summary>
    /// <param name="itemId">The item.</param>
    /// <returns>Whether its segments are needed; not when the same item merely reloaded its stream.</returns>
    public bool Start(Guid itemId)
    {
        lock (_lock)
        {
            if (itemId == _itemId)
            {
                return false;
            }

            _itemId = itemId;
            _runTimeTicks = 0;
            _segments = [];
            _done.Clear();
            return itemId != Guid.Empty;
        }
    }

    /// <summary>Sets the segments of the item that started, unless another one has started since.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="runTimeTicks">Its length.</param>
    /// <param name="segments">Its segments.</param>
    public void Load(Guid itemId, long runTimeTicks, IEnumerable<MediaSegmentDto> segments)
    {
        lock (_lock)
        {
            if (itemId == _itemId)
            {
                _runTimeTicks = runTimeTicks;
                _segments = segments.Where(s => s.EndTicks - s.StartTicks >= MinimumTicks).ToList();
            }
        }
    }

    /// <summary>Forgets the item: something else is played, or the same item again.</summary>
    public void Clear() => Start(Guid.Empty);

    /// <summary>The user goes to a position. If that is inside a segment, they want to see it.</summary>
    /// <param name="positionTicks">The position.</param>
    public void Seeking(long positionTicks)
    {
        lock (_lock)
        {
            _done.UnionWith(_segments.Where(s => s.StartTicks <= positionTicks && positionTicks < s.EndTicks));
        }
    }

    /// <summary>What to do at the position the receiver reported, if anything.</summary>
    /// <param name="itemId">The reported item.</param>
    /// <param name="positionTicks">The reported position.</param>
    /// <param name="intros">Whether intros are skipped.</param>
    /// <param name="credits">Whether credits are skipped.</param>
    /// <param name="hasNext">Whether another item follows in the queue.</param>
    /// <returns>The skip to perform now, or null.</returns>
    public SegmentSkipAction? Check(Guid itemId, long positionTicks, bool intros, bool credits, bool hasNext)
    {
        lock (_lock)
        {
            if (itemId != _itemId)
            {
                return null;
            }

            var segment = _segments.FirstOrDefault(s =>
                ((intros && s.Type == MediaSegmentType.Intro) || (credits && s.Type == MediaSegmentType.Outro))
                && s.StartTicks <= positionTicks
                && positionTicks < s.EndTicks - TimeSpan.TicksPerSecond
                && !_done.Contains(s));
            if (segment is null)
            {
                return null;
            }

            var isCredits = segment.Type == MediaSegmentType.Outro;
            if (isCredits && _runTimeTicks > 0 && _runTimeTicks - segment.EndTicks < SceneAfterCreditsTicks)
            {
                // With nothing to go on to, the credits of the last item just play. Not marked as
                // done: something may still be added to the queue.
                if (!hasNext)
                {
                    return null;
                }

                _done.Add(segment);
                return new SegmentSkipAction(isCredits, null);
            }

            _done.Add(segment);
            return new SegmentSkipAction(isCredits, segment.EndTicks);
        }
    }
}

/// <summary>A skip to perform.</summary>
/// <param name="IsCredits">Whether the credits are skipped, as opposed to an intro.</param>
/// <param name="SeekToTicks">Where to go in the item, or null for the next item.</param>
internal sealed record SegmentSkipAction(bool IsCredits, long? SeekToTicks);
