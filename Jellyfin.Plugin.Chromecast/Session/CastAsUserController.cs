using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// A second cast menu entry for a Chromecast, belonging to one user: whoever casts to it casts as
/// that user, so progress and watch history land on their account (the "Cast as another user"
/// setting). Everything is done by the Chromecast's own <see cref="ChromecastSessionController"/>.
/// <para>
/// The entry's session has that user as its owner, which makes Jellyfin itself guard it: only the
/// user and accounts allowed to control other users' devices see it or can send it anything
/// (<c>SessionManager.GetSessions</c>, <c>AssertCanControl</c>).
/// </para>
/// <para>
/// For the same reason playback must never be reported on this session through
/// <see cref="ISessionManager"/>: the server would add it to the owner's watch history on top of
/// what the receiver reports itself. The state is copied from the main session instead.
/// </para>
/// </summary>
public sealed class CastAsUserController : ISessionController
{
    private readonly ISessionManager _sessionManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="CastAsUserController"/> class.
    /// </summary>
    /// <param name="session">This entry's session.</param>
    /// <param name="chromecastDeviceId">The device id of the Chromecast's own session.</param>
    /// <param name="userId">The user to cast as.</param>
    /// <param name="sessionManager">The session manager.</param>
    public CastAsUserController(SessionInfo session, string chromecastDeviceId, Guid userId, ISessionManager sessionManager)
    {
        Session = session;
        ChromecastDeviceId = chromecastDeviceId;
        UserId = userId;
        _sessionManager = sessionManager;
    }

    /// <summary>Gets this entry's session.</summary>
    public SessionInfo Session { get; }

    /// <summary>Gets the device id of the Chromecast's own session.</summary>
    public string ChromecastDeviceId { get; }

    /// <summary>Gets the user to cast as.</summary>
    public Guid UserId { get; }

    /// <inheritdoc />
    public bool IsSessionActive => Chromecast?.IsSessionActive ?? false;

    /// <inheritdoc />
    public bool SupportsMediaControl => IsSessionActive;

    // Looked up every time: the Chromecast's controller is replaced when its session is.
    private ChromecastSessionController? Chromecast
        => _sessionManager.Sessions
            .SelectMany(s => s.SessionControllers)
            .OfType<ChromecastSessionController>()
            .FirstOrDefault(c => string.Equals(c.DeviceId, ChromecastDeviceId, StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public Task SendMessage<T>(SessionMessageType name, Guid messageId, T data, CancellationToken cancellationToken)
        // As the user's session this also gets their general messages (UserDataChanged and so on).
        => name is SessionMessageType.Play or SessionMessageType.Playstate or SessionMessageType.GeneralCommand
            && Chromecast is { } chromecast
                ? chromecast.HandleMessageAsync(name, data, UserId, cancellationToken)
                : Task.CompletedTask;

    /// <summary>
    /// Makes <paramref name="target"/> show what <paramref name="source"/> is playing, or nothing.
    /// </summary>
    /// <param name="source">The Chromecast's own session, or null when nothing plays as this user.</param>
    /// <param name="target">This entry's session.</param>
    internal static void Mirror(SessionInfo? source, SessionInfo target)
    {
        if (source?.NowPlayingItem is not { } item)
        {
            if (target.NowPlayingItem is not null)
            {
                target.NowPlayingItem = null;
                target.PlayState = new PlayerStateInfo();
                target.LastPausedDate = null;
            }

            return;
        }

        var state = source.PlayState;

        // The server's inactivity timer reads LastPausedDate of every session that has an item and
        // is paused, without a null check, so it has to be there first and go last.
        var paused = state.IsPaused;
        if (paused)
        {
            target.LastPausedDate = source.LastPausedDate ?? target.LastPausedDate ?? DateTime.UtcNow;
        }

        target.PlayState = new PlayerStateInfo
        {
            PositionTicks = state.PositionTicks,
            CanSeek = state.CanSeek,
            IsPaused = paused,
            IsMuted = state.IsMuted,
            VolumeLevel = state.VolumeLevel,
            AudioStreamIndex = state.AudioStreamIndex,
            SubtitleStreamIndex = state.SubtitleStreamIndex,
            MediaSourceId = state.MediaSourceId,
            PlayMethod = state.PlayMethod,
            RepeatMode = state.RepeatMode,
            PlaybackOrder = state.PlaybackOrder,
            LiveStreamId = state.LiveStreamId
        };

        // Keeps the server's 5-minute idle check from reporting a stop (to the user's history).
        target.LastPlaybackCheckIn = DateTime.UtcNow;
        target.NowPlayingItem = item;
        if (!paused)
        {
            target.LastPausedDate = null;
        }
    }

    /// <summary>
    /// Where to start when casting as someone else. The app only knows the position of the user
    /// it is signed in as, so that one is replaced by the position of the user being cast as; a
    /// position picked on purpose (a chapter, or a transfer from the app's player) is kept.
    /// </summary>
    /// <param name="requested">The position in the play request.</param>
    /// <param name="ownPosition">The saved position of the user pressing Play.</param>
    /// <param name="castUserPosition">The saved position of the user being cast as.</param>
    /// <param name="isTransfer">Whether playback moves over from a player in the app.</param>
    /// <returns>The position to start at.</returns>
    internal static long ResolveStartPosition(long? requested, long ownPosition, long castUserPosition, bool isTransfer)
    {
        var position = requested ?? 0;
        return position > 0 && (isTransfer || position != ownPosition) ? position : castUserPosition;
    }
}
