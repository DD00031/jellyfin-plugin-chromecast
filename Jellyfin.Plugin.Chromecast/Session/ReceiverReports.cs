using System;
using System.Collections.Concurrent;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Recognizes playback reports from Jellyfin's receiver that are about nothing: once it was sent a
/// SetRepeatMode (see <see cref="ReadyScreenHold"/>) it reports its state again with every command
/// it gets (<c>window.reportEventType</c> in its maincontroller.ts, which is never reset), also
/// when nothing plays. After a Stop that is the stopped item at position 0, and while the next
/// item loads that item at position 0. Jellyfin saves the position it is told, so the resume point
/// of a movie stopped halfway was gone as soon as anything else was sent - and with another user's
/// token in the meantime, theirs too.
/// </summary>
internal sealed class ReceiverReports
{
    private static readonly ConcurrentDictionary<string, ReceiverReports> ByToken = new(StringComparer.Ordinal);

    private readonly object _lock = new();

    /// <summary>The item that is playing; empty when none is, null when that isn't known yet.</summary>
    private Guid? _playing;

    /// <summary>Marks a token as belonging to a receiver this plugin opened.</summary>
    /// <param name="token">The access token minted for the receiver.</param>
    /// <param name="reports">The Chromecast's reports; the same ones for each of its tokens.</param>
    public static void AddToken(string token, ReceiverReports reports) => ByToken[token] = reports;

    /// <summary>Forgets a receiver's token.</summary>
    /// <param name="token">The access token.</param>
    public static void RemoveToken(string token) => ByToken.TryRemove(token, out _);

    /// <summary>The reports of the receiver using this token.</summary>
    /// <param name="token">The access token of a request.</param>
    /// <returns>The reports, or null if the token isn't a receiver's.</returns>
    public static ReceiverReports? Find(string? token)
        => !string.IsNullOrEmpty(token) && ByToken.TryGetValue(token, out var reports) ? reports : null;

    /// <summary>The receiver reported that an item started (or resumed) playing.</summary>
    /// <param name="itemId">The item.</param>
    public void Started(Guid itemId)
    {
        lock (_lock)
        {
            _playing = itemId;
        }
    }

    /// <summary>The receiver reported that an item stopped.</summary>
    /// <param name="itemId">The item; empty when the receiver left it out.</param>
    public void Stopped(Guid itemId)
    {
        lock (_lock)
        {
            // The stop of the previous item can arrive after the next one started.
            if (itemId == Guid.Empty || _playing is null || _playing == itemId)
            {
                _playing = Guid.Empty;
            }
        }
    }

    /// <summary>
    /// Whether a progress report says nothing: position 0 of an item that isn't playing.
    /// </summary>
    /// <param name="itemId">The item in the report.</param>
    /// <param name="positionTicks">The position in the report.</param>
    /// <returns>True if the report should be ignored.</returns>
    public bool IsMeaningless(Guid itemId, double positionTicks)
    {
        lock (_lock)
        {
            return positionTicks <= 0 && _playing is { } playing && playing != itemId;
        }
    }
}
