using System;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Decides how long the receiver is kept from showing its ready screen while it switches streams.
/// </summary>
/// <remarks>
/// Whenever a stream ends or is replaced and nothing follows in its queue, the receiver shows its
/// ready screen (<c>PlaybackManager.onStop</c>). Replacing a stream (reload for another audio
/// track, NextTrack, PlayNow over something playing) triggers that late - after the new stream
/// was set up, when the old one aborts or its "stopped" report to the server completes. The ready
/// screen then covers the new video for good: it plays on, audible but invisible. With repeat mode
/// RepeatAll something always follows, so the controller turns that on for the switch and off
/// again once the new stream has been playing for a moment.
/// </remarks>
internal sealed class ReadyScreenHold
{
    /// <summary>How long after playback started the old stream's leftovers may still arrive.</summary>
    internal static readonly TimeSpan AfterStart = TimeSpan.FromSeconds(8);

    /// <summary>Upper limit when playback never starts.</summary>
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private readonly object _lock = new();
    private DateTime? _until;

    /// <summary>A stream switch is about to be sent.</summary>
    public void Begin(DateTime now)
    {
        lock (_lock)
        {
            _until = now + Limit;
        }
    }

    /// <summary>The receiver reported that playback started.</summary>
    public void PlaybackStarted(DateTime now)
    {
        lock (_lock)
        {
            if (_until > now + AfterStart)
            {
                _until = now + AfterStart;
            }
        }
    }

    /// <summary>Ends the hold if its time is up.</summary>
    /// <returns>Whether repeat mode has to be turned off again now.</returns>
    public bool TryExpire(DateTime now)
    {
        lock (_lock)
        {
            return _until <= now && EndLocked();
        }
    }

    /// <summary>Ends the hold now (Stop, an error, or a fresh receiver).</summary>
    /// <returns>Whether there was one, so repeat mode has to be turned off again.</returns>
    public bool End()
    {
        lock (_lock)
        {
            return EndLocked();
        }
    }

    private bool EndLocked()
    {
        var active = _until is not null;
        _until = null;
        return active;
    }
}
