using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Picks the audio and subtitle tracks for the next item in the receiver's queue from the ones
/// used for the previous item. The receiver starts every queued item with no track choice, so
/// the server falls back to its defaults (e.g. a forced subtitle track that comes first) even
/// when the user picked another track for the previous episode. jellyfin-web's own player
/// carries the choice over ("set audio and subtitle tracks based on previous item"); this is the
/// same idea, scored on language, forced, hearing impaired, title and codec.
/// </summary>
internal static class TrackCarryOver
{
    /// <summary>
    /// The subtitle track to use for the next item.
    /// </summary>
    /// <param name="previousIndex">The subtitle index used for the previous item; -1 for off.</param>
    /// <param name="previousStreams">The previous item's streams.</param>
    /// <param name="nextStreams">The next item's streams.</param>
    /// <returns>The index to select (-1 for off), or null to keep the server's choice.</returns>
    public static int? PickSubtitle(int? previousIndex, IReadOnlyList<MediaStream> previousStreams, IReadOnlyList<MediaStream> nextStreams)
    {
        if (previousIndex is null)
        {
            return null;
        }

        if (previousIndex < 0)
        {
            return -1;
        }

        return Pick(previousIndex.Value, MediaStreamType.Subtitle, previousStreams, nextStreams);
    }

    /// <summary>
    /// The audio track to use for the next item.
    /// </summary>
    /// <param name="previousIndex">The audio index used for the previous item.</param>
    /// <param name="previousStreams">The previous item's streams.</param>
    /// <param name="nextStreams">The next item's streams.</param>
    /// <returns>The index to select, or null to keep the server's choice.</returns>
    public static int? PickAudio(int? previousIndex, IReadOnlyList<MediaStream> previousStreams, IReadOnlyList<MediaStream> nextStreams)
        => previousIndex is { } index && index >= 0 ? Pick(index, MediaStreamType.Audio, previousStreams, nextStreams) : null;

    private static int? Pick(int previousIndex, MediaStreamType type, IReadOnlyList<MediaStream> previousStreams, IReadOnlyList<MediaStream> nextStreams)
    {
        var previousOfType = previousStreams.Where(s => s.Type == type).ToList();
        var previous = previousOfType.FirstOrDefault(s => s.Index == previousIndex);
        if (previous is null)
        {
            return null;
        }

        var previousPosition = previousOfType.IndexOf(previous);
        var candidates = nextStreams.Where(s => s.Type == type).ToList();

        int? best = null;
        var bestScore = 0;
        for (var position = 0; position < candidates.Count; position++)
        {
            var candidate = candidates[position];

            // Never switch to another language just because the rest matches.
            if (HasLanguage(previous) && HasLanguage(candidate)
                && !string.Equals(previous.Language, candidate.Language, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var score = 0;
            if (HasLanguage(previous) && string.Equals(previous.Language, candidate.Language, StringComparison.OrdinalIgnoreCase))
            {
                score += 4;
            }

            if (previous.IsForced == candidate.IsForced)
            {
                score += 3;
            }

            if (previous.IsHearingImpaired == candidate.IsHearingImpaired)
            {
                score += 2;
            }

            if (!string.IsNullOrEmpty(previous.Title) && string.Equals(previous.Title, candidate.Title, StringComparison.OrdinalIgnoreCase))
            {
                score += 2;
            }

            if (string.Equals(previous.Codec, candidate.Codec, StringComparison.OrdinalIgnoreCase))
            {
                score += 1;
            }

            if (position == previousPosition)
            {
                score += 1;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate.Index;
            }
        }

        return best;
    }

    private static bool HasLanguage(MediaStream stream)
        => !string.IsNullOrEmpty(stream.Language) && !string.Equals(stream.Language, "und", StringComparison.OrdinalIgnoreCase);
}
