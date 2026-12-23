using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Chromecast.Configuration;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Moves the subtitles of a cast earlier or later. Neither the Chromecast nor Jellyfin's receiver
/// can do that, but the receiver loads text subtitles as a WebVTT file from this server, so the
/// file is changed on its way out (<see cref="SubtitleTimingFilter"/>) and the stream reloaded.
/// <para>
/// Jellyfin's apps only offer their own subtitle offset for local playback. What they do show for
/// a remote player is the subtitle tracks listed in its session, which this plugin fills in - so
/// the timing choices are added there as extra "tracks" that the controller recognizes by index.
/// That works in every app without touching the app itself.
/// </para>
/// </summary>
internal static partial class SubtitleTiming
{
    /// <summary>Track index of the "back to normal" choice; the steps follow it.</summary>
    internal const int FirstChoiceIndex = 1_000_000;

    private const int MaxRemembered = 200;

    /// <summary>The choices offered, in milliseconds (positive is later).</summary>
    internal static readonly int[] Steps = [250, -250, 1000, -1000];

    private static readonly object SaveLock = new();

    /// <summary>How far a subtitle track has been moved, in milliseconds.</summary>
    /// <param name="mediaSourceId">The media source the track belongs to.</param>
    /// <param name="index">The track's stream index.</param>
    /// <returns>The offset; positive is later.</returns>
    public static int GetOffset(string? mediaSourceId, int index)
        => (Plugin.Instance?.Configuration.SubtitleTimings ?? [])
            .FirstOrDefault(t => t.Index == index && t.MediaSourceId == Normalize(mediaSourceId))?.OffsetMs ?? 0;

    /// <summary>Remembers how far a subtitle track is moved, so it stays right the next time.</summary>
    /// <param name="mediaSourceId">The media source the track belongs to.</param>
    /// <param name="index">The track's stream index.</param>
    /// <param name="offsetMs">The offset; positive is later, 0 forgets it.</param>
    public static void SetOffset(string mediaSourceId, int index, int offsetMs)
    {
        if (Plugin.Instance is not { } plugin)
        {
            return;
        }

        lock (SaveLock)
        {
            plugin.Configuration.SubtitleTimings = With(plugin.Configuration.SubtitleTimings ?? [], mediaSourceId, index, offsetMs);
            plugin.SaveConfiguration();
        }
    }

    internal static SubtitleTimingEntry[] With(SubtitleTimingEntry[] current, string mediaSourceId, int index, int offsetMs)
    {
        var id = Normalize(mediaSourceId);
        var others = current.Where(t => t.Index != index || t.MediaSourceId != id);
        return offsetMs == 0
            ? others.ToArray()
            : others.Append(new SubtitleTimingEntry { MediaSourceId = id, Index = index, OffsetMs = offsetMs }).TakeLast(MaxRemembered).ToArray();
    }

    internal static string Normalize(string? mediaSourceId)
        => (mediaSourceId ?? string.Empty).Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    /// <summary>
    /// What choosing a "track" from the subtitle menu does to the offset.
    /// </summary>
    /// <param name="index">The chosen index.</param>
    /// <param name="currentMs">The current offset.</param>
    /// <returns>The new offset, or null if this is an ordinary track (or none).</returns>
    internal static int? Apply(int index, int currentMs)
    {
        var choice = index - FirstChoiceIndex;
        if (choice < 0 || choice > Steps.Length)
        {
            return null;
        }

        return choice == 0 ? 0 : currentMs + Steps[choice - 1];
    }

    /// <summary>
    /// The item's streams plus the timing choices, when the subtitle on screen is one that can be
    /// moved (image subtitles are part of the picture).
    /// </summary>
    /// <param name="streams">The session's current streams, possibly with earlier choices.</param>
    /// <param name="subtitleIndex">The active subtitle track.</param>
    /// <param name="offsetMs">That track's offset.</param>
    /// <returns>The streams to show.</returns>
    internal static MediaStream[] AddChoices(IEnumerable<MediaStream> streams, int? subtitleIndex, int offsetMs)
    {
        var real = streams.Where(s => s.Index < FirstChoiceIndex).ToList();
        if (!CanMove(real, subtitleIndex))
        {
            return real.ToArray();
        }

        if (offsetMs != 0)
        {
            real.Add(Choice(FirstChoiceIndex, $"Timing: back to normal (now {Describe(offsetMs)})"));
        }

        for (var i = 0; i < Steps.Length; i++)
        {
            real.Add(Choice(FirstChoiceIndex + 1 + i, "Timing: " + Describe(Steps[i])));
        }

        return real.ToArray();
    }

    /// <summary>Whether the active subtitle is a text track, which the receiver loads as a file.</summary>
    internal static bool CanMove(IEnumerable<MediaStream> streams, int? subtitleIndex)
        => subtitleIndex >= 0 && streams.Any(s => s.Type == MediaStreamType.Subtitle && s.Index == subtitleIndex && s.IsTextSubtitleStream);

    /// <summary>An offset in words, e.g. "0.25 s later".</summary>
    internal static string Describe(int offsetMs)
        => offsetMs == 0
            ? "normal"
            : (Math.Abs(offsetMs) / 1000d).ToString("0.##", CultureInfo.InvariantCulture) + (offsetMs > 0 ? " s later" : " s earlier");

    // DisplayTitle appends the language ("Und" without one) unless the title already contains it.
    private static MediaStream Choice(int index, string title)
        => new() { Type = MediaStreamType.Subtitle, Index = index, Title = title, LocalizedUndefined = "Timing" };

    /// <summary>
    /// Moves every cue of a WebVTT file. Cues that would end before the start are left out.
    /// </summary>
    /// <param name="vtt">The file's text.</param>
    /// <param name="offsetMs">The offset; positive is later.</param>
    /// <returns>The adjusted text.</returns>
    internal static string Shift(string vtt, int offsetMs)
    {
        if (offsetMs == 0)
        {
            return vtt;
        }

        var result = new StringBuilder(vtt.Length + 64);
        var skipping = false;
        foreach (var line in vtt.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var match = CueTiming().Match(line);
            if (match.Success)
            {
                var end = Parse(match.Groups["end"].Value) + offsetMs;
                skipping = end <= 0;
                if (!skipping)
                {
                    var start = Math.Max(0, Parse(match.Groups["start"].Value) + offsetMs);
                    result.Append(Format(start)).Append(" --> ").Append(Format(end)).Append(match.Groups["rest"].Value).Append('\n');
                }

                continue;
            }

            if (!skipping)
            {
                result.Append(line).Append('\n');
            }
        }

        // Split leaves one empty piece after the final line break.
        return result.ToString(0, Math.Max(0, result.Length - 1));
    }

    private static long Parse(string time)
    {
        var parts = time.Split(':', '.');
        var ms = long.Parse(parts[^1], CultureInfo.InvariantCulture)
            + (long.Parse(parts[^2], CultureInfo.InvariantCulture) * 1000)
            + (long.Parse(parts[^3], CultureInfo.InvariantCulture) * 60_000);
        return parts.Length > 3 ? ms + (long.Parse(parts[0], CultureInfo.InvariantCulture) * 3_600_000) : ms;
    }

    private static string Format(long ms)
        => string.Create(CultureInfo.InvariantCulture, $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00}.{ms % 1000:000}");

    [GeneratedRegex(@"^(?<start>(?:\d{2,}:)?\d{2}:\d{2}\.\d{3})[ \t]+-->[ \t]+(?<end>(?:\d{2,}:)?\d{2}:\d{2}\.\d{3})(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex CueTiming();
}
