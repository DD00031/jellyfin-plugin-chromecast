using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Chromecast.Cast;
using Jellyfin.Plugin.Chromecast.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Sharpcaster;
using Sharpcaster.Models;
using Sharpcaster.Models.ChromecastStatus;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Bridges a single Chromecast device into Jellyfin's session/remote-control system. Rather than
/// re-implementing stream URL building, codec negotiation and HLS playback (the likely source of
/// reliability problems in the previous jellycast prototype - see CLAUDE.md), this launches
/// Jellyfin's own cast receiver app - the same one Chrome users already cast to today - and hands
/// off via the exact "connectsdk" protocol jellyfin-web's Chrome sender already speaks. The
/// receiver then authenticates itself with a token minted for the casting user, negotiates its
/// own transcode/direct-play decision (correctly excluding HEVC on hardware that can't decode it),
/// and reports playback progress straight back to the Jellyfin server on its own. This controller
/// only needs to relay commands in, and mirror status back out for the "Play On" UI.
/// </summary>
public sealed class ChromecastSessionController : ISessionController, IAsyncDisposable
{
    /// <summary>The "stable" build of Jellyfin's own cast receiver.</summary>
    private const string StableReceiverAppId = "F007D354";

    /// <summary>The "unstable" build of Jellyfin's own cast receiver.</summary>
    private const string UnstableReceiverAppId = "6F511C87";

    /// <summary>
    /// Matches Jellyfin API JSON casing (PascalCase) for the inner status payload. Two converters
    /// were needed to stop every single incoming status broadcast from failing to deserialize into
    /// <see cref="PlaybackProgressInfo"/> (confirmed by testing: "Could not parse playback status"
    /// logged for every progress update, silently preventing this session's own
    /// OnPlaybackStart/Progress from ever firing - which is also why the "Play On" remote control
    /// UI never showed the now-playing title/artwork for this session, even while the receiver's
    /// own separate, direct API reporting kept working fine):
    /// <list type="bullet">
    /// <item><see cref="JsonStringEnumConverter"/> - the receiver writes enums as strings (e.g.
    /// <c>"PlayMethod":"Transcode"</c>), which the default numeric enum handling rejects.</item>
    /// <item><see cref="FlexibleGuidConverter"/> - the receiver's own internal reporting writes
    /// item ids in Jellyfin's dashless "N" format (e.g. <c>"b565cf7176b943ceb165fece9b26181f"</c>),
    /// which <c>System.Text.Json</c>'s built-in <c>Guid</c> converter rejects outright - it only
    /// accepts the canonical dashed format, unlike the more permissive <c>Guid.Parse(string)</c>.
    /// </item>
    /// </list>
    /// </summary>
    private static readonly JsonSerializerOptions ApiJsonOptions = new()
    {
        Converters =
        {
            new JsonStringEnumConverter(),
            new FlexibleGuidConverter(),
            new LenientInt64Converter(),
            new LenientInt32Converter()
        }
    };

    private readonly SessionInfo _session;
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;
    private readonly IServerApplicationHost _appHost;
    private readonly IUserDataManager _userDataManager;
    private readonly SubtitlePrefetcher _subtitlePrefetcher;
    private readonly IMediaSegmentManager _segmentManager;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ChromecastSessionController> _logger;
    private readonly SemaphoreSlim _connectLock = new(1, 1);

    // Serializes joining/launching the receiver: a cast and the connect handler can both get here
    // at the same moment (Play pressed right after connecting), and must not both LAUNCH.
    private readonly SemaphoreSlim _launchLock = new(1, 1);

    private ChromecastReceiver _receiver;
    private volatile string _serverAddress;
    private ChromecastClient? _client;
    private ConnectSdkChannel? _connectSdkChannel;

    /// <summary>
    /// The running receiver app's CastV2 transport id. Messages for the app (as opposed to the
    /// receiver platform itself) must be addressed to this, not the default "receiver-0"
    /// destination - see <see cref="ConnectSdkChannel.SendCommandAsync"/>.
    /// </summary>
    private string? _appTransportId;

    /// <summary>
    /// Periodically re-sends CONNECT to <see cref="_appTransportId"/> while a cast is active.
    /// CastV2 heartbeat (ping/pong) keeps the "receiver-0" platform connection alive, but the
    /// separate virtual connection to the *app's own* transport id apparently has its own,
    /// shorter idle timeout - observed emptying the receiver's app-transport connection well
    /// under a minute after the initial cast, with the device then sending CLOSE (which
    /// SharpCaster's ConnectionChannel obediently reacts to by tearing down the whole client).
    /// Re-issuing CONNECT is a lightweight, idempotent way to signal continued interest in that
    /// connection - actual PlaybackInfo/progress traffic to the app happens independently on the
    /// receiver's own HTTP connection to Jellyfin, unaffected either way.
    /// </summary>
    private Timer? _appKeepAliveTimer;

    private string? _mintedAccessToken;
    private Guid _mintedTokenUserId;

    /// <summary>Bumped by every cast and Stop, so a delayed receiver close can tell it's been superseded.</summary>
    private int _castGeneration;

    private static readonly object LastTargetLock = new();

    /// <summary>
    /// How long the receiver stays open with nothing playing and no commands (the "Close when
    /// idle after" setting). Also the fallback for a disconnect that goes unnoticed (app killed).
    /// </summary>
    private static TimeSpan IdleCloseAfter
        => TimeSpan.FromMinutes(Math.Max(5, (Plugin.Instance?.Configuration ?? new PluginConfiguration()).IdleCloseMinutes));

    /// <summary>
    /// The Chromecast closes an idle receiver by itself: CAF's IdleTimeoutManager (in
    /// cast_receiver_framework.js) stops the app 5 minutes after it started, after playback ended
    /// or failed, or after a load, and 20 minutes after a pause; time updates during playback
    /// cancel it. Jellyfin's receiver only turns it off (<c>disableIdleTimeout</c>) in its debug
    /// builds. A close 5 minutes (give or take, the keep-alive runs every 5 s) after the receiver
    /// was opened or last reported anything is taken to be that timer; any other close is the
    /// user's (another app, or stopped from the TV or Google Home).
    /// </summary>
    private static readonly TimeSpan DeviceIdleCloseMin = TimeSpan.FromMinutes(4.5);

    private static readonly TimeSpan DeviceIdleCloseMax = TimeSpan.FromMinutes(6);

    /// <summary>The idle screen Chromecasts run when no app is open.</summary>
    private const string BackdropAppId = "E8C28D3C";

    /// <summary>Set while the plugin closes the receiver itself, so that close isn't mistaken for the device's.</summary>
    private volatile bool _closingReceiver;

    /// <summary>When the receiver last launched or reported anything.</summary>
    private long _lastReceiverEventTicks = DateTime.UtcNow.Ticks;

    /// <summary>When the receiver last reported an item loaded.</summary>
    private long _lastPlayingTicks;

    private Guid _lastControllingUserId;

    private int _missedKeepAlives;

    /// <summary>How long mirrored item details stay on the TV before it returns to the ready screen.</summary>
    private static readonly TimeSpan DetailsScreenTime = TimeSpan.FromSeconds(30);

    private volatile bool _showingDetails;

    private DateTime _detailsShownAt;

    /// <summary>
    /// Set when playback was transferred here from a player in a Jellyfin app. jellyfin-web keeps
    /// its player page open as the remote control after a transfer and sends Stop when that page
    /// is closed (video/index.js onViewHideStopPlayback) - indistinguishable from a deliberate
    /// Stop, so the first Stop after a transfer is taken to be that and ignored.
    /// </summary>
    private volatile bool _ignoreNextStop;

    /// <summary>Lets one PlayNow reach the receiver at a time; see <see cref="PlayRequestGate{TRequest}"/>.</summary>
    private readonly PlayRequestGate<CastRequest> _playGate = new(TimeSpan.FromSeconds(15));

    // Track carry-over between queued items (see TrackCarryOver / OnTracksReported).
    private readonly object _tracksLock = new();
    private static readonly TimeSpan NextItemPrefetchDelay = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BrowsePrefetchDelay = TimeSpan.FromSeconds(2);
    private TrackState _tracks;
    private TrackState? _carryFrom;
    private Guid _explicitStartItemId;
    private Guid _startedItemId;
    private readonly PlayQueue _queue = new();

    /// <summary>Keeps the ready screen from covering a video that is being replaced by another.</summary>
    private readonly ReadyScreenHold _readyScreenHold = new();

    /// <summary>
    /// The track change whose stream reload hasn't started playing yet, and how often it may still
    /// be sent again. The receiver asks for the new stream at its current position without
    /// rounding it (<c>getCurrentPositionTicks</c>), and the server rejects a fractional position
    /// with a 400 - about one time in eight. The position moves on, so trying again works.
    /// </summary>
    private StreamReload? _streamReload;

    private const int StreamReloadRetries = 4;

    /// <summary>How long after the last timing choice the stream is reloaded, so several make one reload.</summary>
    private static readonly TimeSpan SubtitleTimingDelay = TimeSpan.FromSeconds(1.2);

    private int _subtitleTimingGeneration;

    // Subtitle extraction started for an item page the user is looking at (DisplayContent);
    // cancelled when they open another item instead of playing this one.
    private readonly object _prefetchLock = new();
    private CancellationTokenSource _browsePrefetchCts = new();
    private Guid _browsePrefetchItem;

    private DateTime _lastNotification;

    /// <summary>The user this receiver was opened for on a connect guess, until a real command confirms it.</summary>
    private Guid _openedOnConnectFor;

    private long _lastActivityTicks = DateTime.UtcNow.Ticks;

    /// <summary>When the last Play/Playstate/GeneralCommand arrived (not other activity).</summary>
    private long _lastCommandTicks;

    /// <summary>
    /// Whether the receiver has an item loaded (playing or paused). Only cleared on positive
    /// evidence from the receiver's own broadcasts, so an unexpected broadcast shape can never
    /// get a playing movie closed as "idle".
    /// </summary>
    private volatile bool _receiverHasItem = true;

    /// <summary>
    /// The item the receiver was last seen playing. The receiver blanks <c>ItemId</c> in the
    /// <c>playbackstop</c> it broadcasts when an item reaches its end, so this is the only thing
    /// left to identify what finished. (From the saffsd fork, 17fb3fd.)
    /// </summary>
    private Guid _reportedItemId;

    /// <summary>Skips intros and credits, when turned on.</summary>
    private readonly SegmentSkip _segmentSkip = new();

    /// <summary>
    /// The item whose credits were skipped and who watched it, until its stop is reported to the
    /// server. Long credits can start before the point where Jellyfin counts an item as watched,
    /// which would leave a finished episode in Continue Watching.
    /// </summary>
    private volatile SkippedCredits? _skippedCredits;

    /// <summary>
    /// Who an account casts as on this Chromecast, chosen in the cast menu ("Cast as"), and when.
    /// Lasts until the account disconnects or the receiver is closed.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (Guid UserId, DateTime At)> _castAsChoices = new();

    /// <summary>What the receiver reports to the server, across the users it is signed in as.</summary>
    private readonly ReceiverReports _serverReports = new();

    /// <summary>The item that was stopped last, until something is played again.</summary>
    private Guid _stoppedItemId;

    private bool _disposed;
    private volatile bool _stale;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChromecastSessionController"/> class.
    /// </summary>
    public ChromecastSessionController(
        SessionInfo session,
        ChromecastReceiver receiver,
        string serverAddress,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IDtoService dtoService,
        IServerApplicationHost appHost,
        IUserDataManager userDataManager,
        SubtitlePrefetcher subtitlePrefetcher,
        IMediaSegmentManager segmentManager,
        ILoggerFactory loggerFactory)
    {
        _session = session;
        _receiver = receiver;
        _serverAddress = serverAddress;
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
        _appHost = appHost;
        _userDataManager = userDataManager;
        _subtitlePrefetcher = subtitlePrefetcher;
        _segmentManager = segmentManager;
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ChromecastSessionController>();
        _sessionManager.PlaybackStopped += OnPlaybackStoppedOnServer;
    }

    /// <inheritdoc />
    public bool IsSessionActive => !_disposed && !_stale && !IsHidden;

    /// <inheritdoc />
    public bool SupportsMediaControl => IsSessionActive;

    /// <summary>
    /// Refreshes the known network location for this device after it responds to a fresh
    /// discovery probe (its IP address may have changed via DHCP, or it moved to another network
    /// and needs another address for the server).
    /// </summary>
    public void UpdateReceiver(ChromecastReceiver receiver, string serverAddress)
    {
        _receiver = receiver;
        _serverAddress = serverAddress;
        _stale = false;
    }

    /// <summary>
    /// Marks this session inactive because the device has not answered discovery recently.
    /// It will reactivate automatically if it is seen again.
    /// </summary>
    public void MarkStale() => _stale = true;

    /// <inheritdoc />
    public Task SendMessage<T>(SessionMessageType name, Guid messageId, T data, CancellationToken cancellationToken)
        => HandleMessageAsync(name, data, Guid.Empty, cancellationToken);

    /// <summary>
    /// Handles a message sent to this Chromecast, or to one of its entries for casting as another
    /// user (<see cref="CastAsUserController"/>).
    /// </summary>
    /// <typeparam name="T">The message's data type.</typeparam>
    /// <param name="name">The message type.</param>
    /// <param name="data">The message's data.</param>
    /// <param name="castAsUserId">The user to cast as; empty for the user sending the command.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the message is handled.</returns>
    internal async Task HandleMessageAsync<T>(SessionMessageType name, T data, Guid castAsUserId, CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        var controllingUserId = data switch
        {
            PlayRequest play => play.ControllingUserId,
            GeneralCommand general => general.ControllingUserId,
            PlaystateRequest playstate when Guid.TryParse(playstate.ControllingUserId, out var id) => id,
            _ => Guid.Empty
        };

        // Looked up before this command counts as activity, which would revive an old choice.
        var chosenUserId = castAsUserId == Guid.Empty ? GetCastAs(controllingUserId)?.UserId ?? Guid.Empty : Guid.Empty;

        // As an additional user (see AddViewer) this session also receives that user's general
        // server messages, such as UserDataChanged; only commands count as activity.
        if (name is SessionMessageType.Play or SessionMessageType.Playstate or SessionMessageType.GeneralCommand)
        {
            MarkActivity();
            Interlocked.Exchange(ref _lastCommandTicks, DateTime.UtcNow.Ticks);
        }

        if (controllingUserId != Guid.Empty)
        {
            _lastControllingUserId = controllingUserId;
            _openedOnConnectFor = Guid.Empty;
            AddViewer(controllingUserId);
            if (castAsUserId != Guid.Empty)
            {
                AddCastAsViewer(controllingUserId, castAsUserId);
            }

            RememberAsLastTarget(controllingUserId);

            // This is the Chromecast the user actually picked - close any other one that was
            // opened on the connect guess (see OnRemoteControlStartedAsync).
            foreach (var other in _sessionManager.Sessions.SelectMany(s => s.SessionControllers).OfType<ChromecastSessionController>())
            {
                if (!ReferenceEquals(other, this))
                {
                    _ = other.CloseIfOpenedOnConnectForAsync(controllingUserId);
                }
            }
        }

        castAsUserId = chosenUserId != Guid.Empty ? chosenUserId : castAsUserId;
        try
        {
            var task = name switch
            {
                SessionMessageType.Play => SendPlayCommand(data is PlayRequest play ? new CastRequest(play, castAsUserId) : null, cancellationToken),
                SessionMessageType.Playstate => SendPlaystateCommand(data as PlaystateRequest, cancellationToken),
                SessionMessageType.GeneralCommand => SendGeneralCommand(data as GeneralCommand, castAsUserId, cancellationToken),
                _ => Task.CompletedTask
            };
            await task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Belt-and-suspenders on top of the per-command try/catches below: Jellyfin's
            // SessionManager does not appear to await/observe the task this method returns, so
            // anything thrown before reaching one of those inner try blocks (e.g. while resolving
            // items from the library, before SendPlayCommandCoreAsync is ever called) would
            // otherwise vanish with no log at all.
            _logger.LogError(ex, "Error handling {MessageType} command for Chromecast {Name}", name, _receiver.Name);
        }
    }

    /// <summary>
    /// Sets who an account casts as on this Chromecast from now on (the cast menu's "Cast as").
    /// What is already playing keeps playing as the user it was started for.
    /// </summary>
    /// <param name="accountId">The account doing the casting.</param>
    /// <param name="castAsUserId">The user to cast as; empty, or the account itself, for nobody else.</param>
    public void SetCastAs(Guid accountId, Guid castAsUserId)
    {
        if (accountId == Guid.Empty || castAsUserId == Guid.Empty || castAsUserId == accountId)
        {
            _castAsChoices.TryRemove(accountId, out _);
            return;
        }

        _castAsChoices[accountId] = (castAsUserId, DateTime.UtcNow);
    }

    /// <summary>
    /// Gets who an account chose to cast as on this Chromecast.
    /// </summary>
    /// <param name="accountId">The account doing the casting.</param>
    /// <returns>The user and when they were chosen, or null for the account itself.</returns>
    public (Guid UserId, DateTime At)? GetCastAs(Guid accountId)
    {
        if (Plugin.Instance?.Configuration.CastAsMenu != true || !_castAsChoices.TryGetValue(accountId, out var choice))
        {
            return null;
        }

        // A disconnect can go unnoticed (app closed). With the receiver open the idle close ends
        // this; without it, don't let the choice surprise anyone later.
        var lastUse = Math.Max(choice.At.Ticks, Interlocked.Read(ref _lastCommandTicks));
        if (_appTransportId is null && DateTime.UtcNow.Ticks - lastUse > IdleCloseAfter.Ticks)
        {
            _castAsChoices.TryRemove(accountId, out _);
            return null;
        }

        return choice;
    }

    /// <summary>Gets the user whose account is used for what is playing; empty when nothing is.</summary>
    public Guid PlayingAsUserId => _appTransportId is not null && _mintedAccessToken is not null && _session.NowPlayingItem is not null ? _mintedTokenUserId : Guid.Empty;

    /// <summary>A play request and the user to play it as (empty for whoever sent it).</summary>
    private sealed record CastRequest(PlayRequest Command, Guid CastAsUserId);

    /// <summary>The user whose account a cast uses: the one chosen to cast as, or the sender.</summary>
    private User? GetCastUser(Guid castAsUserId, Guid controllingUserId)
    {
        var id = castAsUserId != Guid.Empty ? castAsUserId : controllingUserId;
        return id == Guid.Empty ? null : _userManager.GetUserById(id);
    }

    private async Task SendPlayCommand(CastRequest? request, CancellationToken cancellationToken)
    {
        if (request?.Command is not { ItemIds.Length: > 0 } command)
        {
            return;
        }

        var user = GetCastUser(request.CastAsUserId, command.ControllingUserId);
        if (request.CastAsUserId != Guid.Empty && user is null)
        {
            _logger.LogWarning("The user to cast as on {Name} no longer exists", _receiver.Name);
            return;
        }

        var found = command.ItemIds
            .Select(id => _libraryManager.GetItemById(id))
            .Where(item => item is not null)
            .ToList();

        // Only the item to start with needs its details (its media source); see ToStub.
        var startIndex = GetStartIndex(command, found.Count);
        var dtoOptions = new DtoOptions(true);
        var stubOptions = new DtoOptions(false) { EnableImages = false, EnableUserData = false };
        var items = found
            .Select((item, index) => _dtoService.GetBaseItemDto(item!, index == startIndex ? dtoOptions : stubOptions, user))
            .ToList();

        if (items.Count == 0)
        {
            _logger.LogWarning("Chromecast play requested but none of the requested items could be resolved");
            return;
        }

        try
        {
            await SendPlayCommandCoreAsync(request, items, user, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Jellyfin's SessionManager does not appear to await/observe the task this method
            // returns (commands are broadcast to every session controller without necessarily
            // waiting on each one) - an exception left to propagate out of here would vanish
            // silently instead of ever reaching a log, which is exactly what made an earlier bug
            // in this method look like a silent hang instead of the fault it actually was.
            _logger.LogError(ex, "Error casting to Chromecast {Name}", _receiver.Name);
            NotifyUser(command.ControllingUserId, $"Casting to {DisplayName} failed. Try again.");

            // A failure here (e.g. a write to a dead SslStream because the device closed the
            // connection between casts without us noticing) means the cached client can no
            // longer be trusted - without this, every subsequent cast attempt would keep
            // failing the same way against the same broken connection. The next attempt will
            // reconnect from scratch via EnsureConnectedAsync.
            InvalidateConnection();
        }
    }

    /// <summary>
    /// Drops the cached CastV2 connection so the next cast attempt reconnects from scratch,
    /// without trying to gracefully close a connection that may already be dead.
    /// </summary>
    private void InvalidateConnection()
    {
        _client = null;
        _connectSdkChannel = null;
        _appTransportId = null;
        StopAppKeepAlive();
        ForgetPlayRequests();
        _showingDetails = false;
        _ignoreNextStop = false;
        Interlocked.Exchange(ref _missedKeepAlives, 0);
        MirrorToCastAsEntries();
    }

    /// <summary>
    /// Shows a short message in the Jellyfin app of the user who is casting, so a failed cast
    /// doesn't just look like nothing happened. The command doesn't say which of the user's
    /// devices sent it, so this goes to the one that was active most recently.
    /// </summary>
    private void NotifyUser(Guid userId, string text, bool always = false)
    {
        var now = DateTime.UtcNow;
        if (userId == Guid.Empty || (!always && now - _lastNotification < TimeSpan.FromSeconds(10)))
        {
            return;
        }

        _lastNotification = now;

        try
        {
            var target = _sessionManager.Sessions
                .Where(s => s.UserId.Equals(userId) && s.IsActive && !s.SessionControllers.Any(c => c is ChromecastSessionController or CastAsUserController))
                .OrderByDescending(s => s.LastActivityDate)
                .FirstOrDefault();
            if (target is null)
            {
                return;
            }

            _ = _sessionManager
                .SendMessageCommand(_session.Id, target.Id, new MessageCommand { Header = "Chromecast", Text = text, TimeoutMs = 8000 }, CancellationToken.None)
                .ContinueWith(t => _logger.LogDebug(t.Exception, "Could not show a message in the casting app"), CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not show a message in the casting app");
        }
    }

    /// <summary>
    /// Lets <paramref name="userId"/>'s clients follow this Chromecast. Jellyfin only sends a
    /// non-admin client live session updates for sessions that contain its user
    /// (SessionInfoWebSocketListener), and jellyfin-web treats a remote player missing from an
    /// update as gone and switches back to itself - so without this a non-admin was disconnected
    /// on the first playback event after casting. The session keeps no primary user, so it still
    /// shows in everyone's cast menu, and the server records no watch history for additional
    /// users of such a session (SessionManager.GetUsers returns none when UserId is empty).
    /// </summary>
    /// <param name="userId">The user.</param>
    public void AddViewer(Guid userId)
    {
        if (userId == Guid.Empty || _session.ContainsUser(userId))
        {
            return;
        }

        try
        {
            _sessionManager.AddAdditionalUser(string.Empty, _session.Id, userId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not let user {UserId} follow Chromecast {Name}", userId, _receiver.Name);
        }
    }

    /// <summary>
    /// The same as <see cref="AddViewer"/> for this Chromecast's entries for casting as someone
    /// else. Only for users allowed to control other users' devices: being added also grants
    /// control. Nothing is ever reported on those sessions, so it adds no watch history either.
    /// </summary>
    /// <param name="userId">The user.</param>
    /// <param name="castAsUserId">The entry's user, or empty for all entries.</param>
    public void AddCastAsViewer(Guid userId, Guid castAsUserId = default)
    {
        foreach (var entry in CastAsEntries)
        {
            if (entry.Session.ContainsUser(userId) || (castAsUserId != Guid.Empty && entry.UserId != castAsUserId))
            {
                continue;
            }

            try
            {
                _sessionManager.AddAdditionalUser(string.Empty, entry.Session.Id, userId);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not let user {UserId} follow {Name}", userId, entry.Session.DeviceName);
            }
        }
    }

    /// <summary>
    /// Undoes <see cref="AddViewer"/> once the user disconnected from the remote player.
    /// </summary>
    /// <param name="userId">The user.</param>
    public void RemoveViewer(Guid userId)
    {
        foreach (var entry in CastAsEntries.Where(e => userId != Guid.Empty && e.UserId != userId && e.Session.ContainsUser(userId)))
        {
            _sessionManager.RemoveAdditionalUser(string.Empty, entry.Session.Id, userId);
        }

        if (userId == Guid.Empty || !_session.ContainsUser(userId))
        {
            return;
        }

        try
        {
            _sessionManager.RemoveAdditionalUser(string.Empty, _session.Id, userId);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not stop user {UserId} following Chromecast {Name}", userId, _receiver.Name);
        }
    }

    private void MarkActivity() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

    private void StopAppKeepAlive()
    {
        _appKeepAliveTimer?.Dispose();
        _appKeepAliveTimer = null;
    }

    private void StartAppKeepAlive(ChromecastClient client, string transportId)
    {
        StopAppKeepAlive();
        var interval = TimeSpan.FromSeconds(5);
        _appKeepAliveTimer = new Timer(_ => AppKeepAliveTick(client, transportId), null, interval, interval);
    }

    private static async Task<ChromecastStatus?> PingAsync(ChromecastClient client, string transportId)
    {
        await client.ConnectionChannel.ConnectAsync(transportId).ConfigureAwait(false);
        return await client.ReceiverChannel.GetChromecastStatusAsync().ConfigureAwait(false);
    }

    private static string CurrentAppId
        => (Plugin.Instance?.Configuration ?? new PluginConfiguration()).UseUnstableReceiver ? UnstableReceiverAppId : StableReceiverAppId;

    /// <summary>Since when nothing has been playing and nothing was sent to this Chromecast.</summary>
    private DateTime IdleSince => new(Math.Max(Interlocked.Read(ref _lastActivityTicks), Interlocked.Read(ref _lastPlayingTicks)), DateTimeKind.Utc);

    /// <summary>
    /// The receiver closed without the plugin asking: either the device dropped our connection
    /// (what happens when the app stops - its transport sends CLOSE) or the keep-alive found it
    /// gone from the device's app list. If that looks like the Chromecast's own idle timer and the
    /// "Close when idle after" time isn't up, reopen it on the ready screen; otherwise disconnect
    /// the Jellyfin apps connected to it, which would still show the Chromecast as connected.
    /// </summary>
    private async Task OnReceiverClosedOnDeviceAsync(ChromecastStatus? status)
    {
        try
        {
            var now = DateTime.UtcNow;
            var quietFor = now - new DateTime(Interlocked.Read(ref _lastReceiverEventTicks), DateTimeKind.Utc);

            if (status is null)
            {
                // Only the connection dropped: look at the device itself. A network hiccup or a
                // heartbeat timeout drops it too, with the receiver (and a movie) still running.
                var client = await EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);
                if (client is null)
                {
                    await RevokeAccessTokenAsync().ConfigureAwait(false);
                    return;
                }

                status = await client.ReceiverChannel.GetChromecastStatusAsync().WithTimeoutAsync(CastTimeout.Command, "Checking the receiver").ConfigureAwait(false);
                if (status?.Applications?.Any(a => a.AppId == CurrentAppId) == true)
                {
                    _logger.LogInformation("The Jellyfin receiver on {Name} is still running, reconnected to it", _receiver.Name);
                    await EnsureReceiverAppAsync(client, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }

            var idleFor = now - IdleSince;
            var otherApp = status?.Applications?.FirstOrDefault(a => a.AppId != CurrentAppId && a.AppId != BackdropAppId);
            var idleTimer = otherApp is null && quietFor >= DeviceIdleCloseMin && quietFor <= DeviceIdleCloseMax;

            _appTransportId = null;
            StopAppKeepAlive();
            ForgetPlayRequests();
            _showingDetails = false;
            _ignoreNextStop = false;

            if (idleTimer && idleFor < IdleCloseAfter)
            {
                _logger.LogInformation(
                    "Chromecast {Name} closed the idle Jellyfin receiver by itself; reopening it (closes after {Minutes} minutes without use)",
                    _receiver.Name,
                    IdleCloseAfter.TotalMinutes);
                if (await ReopenReadyScreenAsync().ConfigureAwait(false))
                {
                    return;
                }
            }

            _logger.LogInformation(
                "Jellyfin is no longer open on {Name} ({Reason}); disconnecting the Jellyfin apps connected to it",
                _receiver.Name,
                otherApp is not null ? $"{otherApp.DisplayName} was opened" : idleTimer ? "closed by the Chromecast after being idle" : "closed on the device");
            await RevokeAccessTokenAsync().ConfigureAwait(false);
            await DisconnectClientsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling the Jellyfin receiver closing on {Name}", _receiver.Name);
        }
    }

    private async Task<bool> ReopenReadyScreenAsync()
    {
        var client = await EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);
        if (client is null || _connectSdkChannel is null)
        {
            return false;
        }

        var userId = _mintedTokenUserId != Guid.Empty ? _mintedTokenUserId : _lastControllingUserId;
        var (accessToken, user) = await GetAccessTokenAsync(userId == Guid.Empty ? null : _userManager.GetUserById(userId), CancellationToken.None).ConfigureAwait(false);
        if (accessToken is null || user is null)
        {
            return false;
        }

        var (transportId, _) = await EnsureReceiverAppAsync(client, CancellationToken.None).ConfigureAwait(false);
        if (transportId is null)
        {
            return false;
        }

        await _connectSdkChannel.SendCommandAsync("Identify", user.Id, accessToken, _serverAddress, _receiver.Name, null, transportId).ConfigureAwait(false);

        // Only the ready screen is up, so the plugin's own idle close applies.
        _receiverHasItem = false;
        return true;
    }

    /// <summary>
    /// Makes every Jellyfin app connected to this Chromecast let go of it. Clients only do that
    /// when the remote player disappears from the server's session list (jellyfin-web
    /// <c>sessionPlayer</c> <c>processUpdatedSessions</c> switches back to the local player), so the
    /// session is ended; that disposes this controller, and the discovery manager registers the
    /// Chromecast again a few seconds later (<c>OnSessionEnded</c>).
    /// </summary>
    private async Task DisconnectClientsAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            // Apps may be connected to an entry for casting as someone else instead. The discovery
            // manager puts those back together with the Chromecast itself.
            foreach (var entry in CastAsEntries.ToList())
            {
                await Discovery.ChromecastDiscoveryManager.EndCastAsEntryAsync(_sessionManager, entry).ConfigureAwait(false);
            }

            await _sessionManager.ReportSessionEnded(_session.Id).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not disconnect the Jellyfin apps from Chromecast {Name}", _receiver.Name);
        }
    }

    /// <summary>
    /// Forgets a connection that turned out to be dead (device unplugged or rebooted), so the
    /// next command reconnects and relaunches instead of talking to a socket nobody reads.
    /// </summary>
    private void HandleConnectionLost(ChromecastClient client, string reason)
    {
        if (!ReferenceEquals(_client, client))
        {
            return;
        }

        _logger.LogInformation("Lost the connection to Chromecast {Name}: {Reason}", _receiver.Name, reason);
        client.Disconnected -= OnClientDisconnected;
        InvalidateConnection();
        _ = RevokeAccessTokenAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error closing the dead connection to {Name}", _receiver.Name);
            }
        });
    }

    /// <summary>
    /// Checks that a cached connection still answers before it is relied on. A send into a dead
    /// TCP connection does not fail - it just vanishes - so without this the first command after
    /// the Chromecast was restarted was silently lost.
    /// </summary>
    private async Task EnsureAliveAsync()
    {
        var client = _client;
        if (client is null)
        {
            return;
        }

        try
        {
            var status = client.ReceiverChannel.GetChromecastStatusAsync();
            if (await Task.WhenAny(status, Task.Delay(TimeSpan.FromSeconds(2.5))).ConfigureAwait(false) == status)
            {
                // The connection is fine, but the receiver may have been closed behind our back
                // (another app was cast to the device, or it restarted and we reconnected).
                var current = await status.ConfigureAwait(false);
                if (_appTransportId is { } transportId && current?.Applications?.Any(a => a.TransportId == transportId) != true)
                {
                    _logger.LogInformation("The Jellyfin receiver on {Name} is no longer running", _receiver.Name);
                    _appTransportId = null;
                    StopAppKeepAlive();
                    ForgetPlayRequests();
                    _showingDetails = false;
                    _ignoreNextStop = false;
                }

                return;
            }

            HandleConnectionLost(client, "no answer to a status request");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Status request to {Name} failed", _receiver.Name);
            HandleConnectionLost(client, "a status request failed");
        }
    }

    /// <summary>
    /// Tries a direct connection to the Chromecast's cast port.
    /// </summary>
    /// <returns>Whether the device answered within two seconds.</returns>
    public async Task<bool> ProbeAsync()
    {
        try
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(Host, Port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Marks this Chromecast as gone (it answers neither discovery nor a direct connection).
    /// </summary>
    public void OnUnreachable()
    {
        MarkStale();
        if (_client is { } client)
        {
            HandleConnectionLost(client, "the device is unreachable");
        }
    }

    private async void AppKeepAliveTick(ChromecastClient client, string transportId)
    {
        try
        {
            // Re-issuing CONNECT to the app's own transport alone was NOT enough to prevent the
            // device disconnecting ~28-30s after a cast (confirmed by testing) - that's a
            // non-standard use of the connection namespace the receiver *platform* likely doesn't
            // treat as "sender is still here" for its own liveness accounting. A standard
            // RECEIVER_STATUS request on "receiver-0", which is what a normal Chrome/Android
            // sender periodically does anyway, is the traffic pattern the platform actually
            // watches for.
            // SharpCaster requests have no timeout: against a device that was unplugged or
            // rebooted they simply never complete. Two silent ticks in a row means it is gone.
            var ping = PingAsync(client, transportId);
            if (await Task.WhenAny(ping, Task.Delay(TimeSpan.FromSeconds(4))).ConfigureAwait(false) != ping)
            {
                if (Interlocked.Increment(ref _missedKeepAlives) >= 2)
                {
                    HandleConnectionLost(client, "it stopped answering");
                }

                return;
            }

            var status = await ping.ConfigureAwait(false);
            Interlocked.Exchange(ref _missedKeepAlives, 0);
            MirrorToCastAsEntries();

            if (status?.Applications is { } apps && !apps.Any(a => a.TransportId == transportId) && _appTransportId == transportId && !_closingReceiver)
            {
                await OnReceiverClosedOnDeviceAsync(status).ConfigureAwait(false);
                return;
            }

            // Lets a waiting play request through if the receiver never reported the previous one.
            OnReceiverReported(string.Empty, Guid.Empty);

            if (_readyScreenHold.TryExpire(DateTime.UtcNow))
            {
                await SetRepeatModeAsync("RepeatNone").ConfigureAwait(false);
            }

            // Clients don't say when an item page is left, so the mirrored details would stay
            // on the TV indefinitely; go back to the ready screen after a while instead.
            if (_showingDetails && !_receiverHasItem && DateTime.UtcNow - _detailsShownAt > DetailsScreenTime)
            {
                _showingDetails = false;
                await SendReceiverCommandAsync("Identify", null).ConfigureAwait(false);
            }

            // Clients send nothing when they disconnect from a cast target, and this keep-alive
            // would otherwise hold an idle Jellyfin screen on the TV forever.
            var idleFor = DateTime.UtcNow - IdleSince;
            if (!_receiverHasItem && idleFor > IdleCloseAfter)
            {
                _logger.LogInformation("Jellyfin receiver on {Name} has been idle for {Minutes:0} minutes, closing it", _receiver.Name, idleFor.TotalMinutes);
                MarkActivity();
                await CloseReceiverAppAsync().ConfigureAwait(false);
                await DisconnectClientsAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // The connection is probably already dead at this point; the next real command will
            // discover that (via InvalidateConnection) and reconnect. Nothing further to do here.
            _logger.LogDebug(ex, "Chromecast {Name} app keep-alive failed", _receiver.Name);
        }
    }

    private async Task SendPlayCommandCoreAsync(CastRequest request, List<BaseItemDto> items, User? user, CancellationToken cancellationToken)
    {
        var command = request.Command;
        Interlocked.Increment(ref _castGeneration);

        // PlayNext/PlayLast mean "add to the queue of whatever is already casting" - they must
        // never go through the launch-a-fresh-app path below. Sending them there anyway (the
        // original bug: this method always launched fresh and sent "PlayNow" regardless of what
        // PlayCommand actually asked for) restarts the receiver app mid-playback, which is what
        // "adding to the queue crashed the whole stream" turned out to mean - confirmed by testing.
        if (command.PlayCommand is PlayCommand.PlayNext or PlayCommand.PlayLast)
        {
            await SendQueueCommandAsync(command, items).ConfigureAwait(false);
            return;
        }

        var firstItemId = items[GetStartIndex(command, items.Count)].Id;
        if (!_playGate.TryBegin(firstItemId, request, DateTime.UtcNow))
        {
            _logger.LogDebug("{Name} is still loading the previous request; {ItemName} will follow", _receiver.Name, items[0].Name);
            return;
        }

        var sent = false;
        try
        {
            sent = await SendPlayNowAsync(request, items, user, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!sent)
            {
                _playGate.Abort(firstItemId);
            }
        }
    }

    /// <summary>
    /// Called for every receiver status broadcast: once the receiver reports the item it was
    /// asked to load (or an error), the next waiting play request may go out.
    /// </summary>
    private void OnReceiverReported(string type, Guid itemId)
    {
        if (_playGate.Report(type, itemId, DateTime.UtcNow) is { } next)
        {
            _ = SendPlayCommand(next, CancellationToken.None);
        }
    }

    /// <summary>
    /// The item in a play request's list to start with: "play from here" sends the whole list
    /// plus an index.
    /// </summary>
    internal static int GetStartIndex(PlayRequest command, int itemCount)
        => command.StartIndex is { } index && index > 0 && index < itemCount ? index : 0;

    /// <summary>
    /// Whether this cast continues something the same user was just watching in a Jellyfin app's
    /// own player (the "cast" button inside the player), as opposed to starting it from a page.
    /// </summary>
    private bool IsTransferFromLocalPlayer(PlayRequest command, List<BaseItemDto> items)
    {
        if (command.ControllingUserId == Guid.Empty || (command.StartPositionTicks ?? 0) <= 0)
        {
            return false;
        }

        var itemId = items[GetStartIndex(command, items.Count)].Id;
        var playingLocally = _sessionManager.Sessions.Any(s =>
            s.UserId.Equals(command.ControllingUserId)
            && s.NowPlayingItem?.Id == itemId
            && !string.Equals(s.Client, "Chromecast", StringComparison.Ordinal));
        return playingLocally || RemoteControlListener.WasJustPlayedLocally(command.ControllingUserId, itemId);
    }

    /// <summary>
    /// The start position for a cast as someone other than the user pressing Play; see
    /// <see cref="CastAsUserController.ResolveStartPosition"/>.
    /// </summary>
    private long GetStartPositionFor(User castUser, PlayRequest command, List<BaseItemDto> items, bool isTransfer)
    {
        var item = _libraryManager.GetItemById(items[GetStartIndex(command, items.Count)].Id);
        if (item is null)
        {
            return command.StartPositionTicks ?? 0;
        }

        var sender = command.ControllingUserId == Guid.Empty ? null : _userManager.GetUserById(command.ControllingUserId);
        var own = sender is null ? 0 : _userDataManager.GetUserData(sender, item)?.PlaybackPositionTicks ?? 0;
        var theirs = _userDataManager.GetUserData(castUser, item)?.PlaybackPositionTicks ?? 0;
        var position = CastAsUserController.ResolveStartPosition(command.StartPositionTicks, own, theirs, isTransfer);
        _logger.LogInformation("Casting to {Name} as {User}, starting at {Position}", _receiver.Name, castUser.Username, TimeSpan.FromTicks(position));
        if (theirs > 0 && position == theirs)
        {
            NotifyUser(command.ControllingUserId, $"Continuing where {castUser.Username} left off ({TimeSpan.FromTicks(position):h\\:mm\\:ss}).");
        }

        return position;
    }

    /// <summary>
    /// The receiver reports to Jellyfin with the token of the last message it got. Starting
    /// something as another user while an item plays would therefore report the end of that item
    /// under the new user, so it is stopped - and reported - under its own user first.
    /// </summary>
    private async Task StopForUserSwitchAsync(User? user)
    {
        if (user is null
            || _mintedAccessToken is null
            || _mintedTokenUserId == user.Id
            || _appTransportId is null
            || !_receiverHasItem
            || _session.NowPlayingItem is null)
        {
            return;
        }

        _logger.LogInformation("Stopping what is playing on {Name} before casting as {User}", _receiver.Name, user.Username);
        lock (_tracksLock)
        {
            _queue.Clear();
            _carryFrom = null;
        }

        await ReleaseReadyScreenAsync().ConfigureAwait(false);
        await SendReceiverCommandAsync("Stop", null).ConfigureAwait(false);
        for (var i = 0; i < 25 && _receiverHasItem; i++)
        {
            await Task.Delay(200).ConfigureAwait(false);
        }

        // The broadcast comes before the report to the server completes.
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }

    private void ForgetPlayRequests()
    {
        _streamReload = null;
        _segmentSkip.Clear();
        _playGate.Clear();
        lock (_tracksLock)
        {
            _tracks = default;
            _carryFrom = null;
            _explicitStartItemId = Guid.Empty;
            _startedItemId = Guid.Empty;
            _queue.Clear();
        }
    }

    /// <summary>
    /// Has the server extract the item's embedded subtitles now rather than when the receiver
    /// asks for them (see <see cref="SubtitlePrefetcher"/>). An extraction started for an item
    /// page is cancelled when another item page is opened, and kept when the item is played.
    /// </summary>
    private void PrefetchSubtitles(Guid itemId, bool browsing)
    {
        lock (_prefetchLock)
        {
            if (browsing && itemId == _browsePrefetchItem)
            {
                return;
            }

            if (itemId != _browsePrefetchItem)
            {
                _browsePrefetchCts.Cancel();
            }

            // Not cancelled when it's the same item: that extraction now belongs to the playback.
            _browsePrefetchCts = new CancellationTokenSource();
            _browsePrefetchItem = browsing ? itemId : Guid.Empty;
            // Item pages only once the user stays on one, so scrolling through doesn't read files.
            if (browsing)
            {
                _subtitlePrefetcher.Prefetch(itemId, BrowsePrefetchDelay, cancellationToken: _browsePrefetchCts.Token);
            }
            else
            {
                _subtitlePrefetcher.Prefetch(itemId, urgent: true);
            }
        }
    }

    private async Task<bool> SendPlayNowAsync(CastRequest request, List<BaseItemDto> items, User? user, CancellationToken cancellationToken)
    {
        var command = request.Command;
        // Before anything else: the receiver asks for the subtitles 5-20 s from now.
        PrefetchSubtitles(items[GetStartIndex(command, items.Count)].Id, browsing: false);

        await EnsureAliveAsync().ConfigureAwait(false);
        var client = await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
        if (client is null || _connectSdkChannel is null)
        {
            NotifyUser(command.ControllingUserId, $"Couldn't reach {DisplayName}. Check that it is switched on and on the same network as the server.");
            return false;
        }

        // The receiver keeps its own internal queue from the item list (like jellyfin-web's
        // Chrome sender does), so NextTrack/PreviousTrack below are just forwarded commands -
        // this controller does not need to track queue position itself.
        await StopForUserSwitchAsync(user).ConfigureAwait(false);
        var (accessToken, controllingUser) = await GetAccessTokenAsync(user, cancellationToken).ConfigureAwait(false);
        if (accessToken is null || controllingUser is null)
        {
            return false;
        }

        _logger.LogInformation("Casting {Count} item(s) starting with {ItemName} to {DeviceName}", items.Count, items[GetStartIndex(command, items.Count)].Name, _receiver.Name);

        var (transportId, launched) = await EnsureReceiverAppAsync(client, cancellationToken).ConfigureAwait(false);
        if (transportId is null)
        {
            NotifyUser(command.ControllingUserId, $"{DisplayName} didn't open the Jellyfin app. Try again in a moment.");
            return false;
        }

        // "Identify" shows the receiver's own branded "ready" screen
        // (DocumentManager.setAppStatus(Waiting)); only meaningful on a fresh launch.
        if (launched)
        {
            await _connectSdkChannel.SendCommandAsync("Identify", controllingUser.Id, accessToken, _serverAddress, _receiver.Name, null, transportId).ConfigureAwait(false);
        }

        _streamReload = null;
        _segmentSkip.Clear();
        var isTransfer = IsTransferFromLocalPlayer(command, items);
        var options = BuildPlayNowOptions(items, command);
        if (request.CastAsUserId != Guid.Empty && request.CastAsUserId != command.ControllingUserId)
        {
            options.StartPositionTicks = GetStartPositionFor(controllingUser, command, items, isTransfer);
        }

        var queue = GetReceiverQueue(items, controllingUser);
        var batches = SplitItems(options);
        if (batches[0].Start > 0)
        {
            queue.RemoveRange(0, batches[0].Start);
            _logger.LogInformation("The queue is too long to send as a whole; leaving out the first {Count} item(s) before the one to start with", batches[0].Start);
        }

        if (!launched)
        {
            await HoldReadyScreenAsync().ConfigureAwait(false);
        }

        // The tracks of this item are the caller's choice (or the server's default), not
        // something to carry over from whatever played before.
        lock (_tracksLock)
        {
            _tracks = default;
            _carryFrom = null;
            _explicitStartItemId = items[GetStartIndex(command, items.Count)].Id;
            _startedItemId = Guid.Empty;
            _queue.Reset(queue);
        }

        // Playing the same item again: its reports mean something from here on.
        _stoppedItemId = _stoppedItemId == items[GetStartIndex(command, items.Count)].Id ? Guid.Empty : _stoppedItemId;
        await SendItemsAsync(_connectSdkChannel, "PlayNow", controllingUser.Id, accessToken, options, batches, transportId).ConfigureAwait(false);
        _showingDetails = false;
        _ignoreNextStop = isTransfer;
        if (_ignoreNextStop)
        {
            _logger.LogInformation("Playback of {ItemName} was transferred to {DeviceName} from a player in the app", items[GetStartIndex(command, items.Count)].Name, _receiver.Name);
        }

        return true;
    }

    /// <summary>
    /// Joins the Jellyfin receiver if it is already running on the device, otherwise launches it.
    /// Relaunching on every cast (the previous behavior) discarded the receiver's own state -
    /// notably its bitrate measurement, which it otherwise caches for 10 minutes and which costs
    /// ~8 seconds of /Playback/BitrateTest downloads before every fresh playback.
    /// </summary>
    /// <returns>The app's transport id (null on failure), and whether it was freshly launched.</returns>
    private async Task<(string? TransportId, bool Launched)> EnsureReceiverAppAsync(ChromecastClient client, CancellationToken cancellationToken)
    {
        await _launchLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await EnsureReceiverAppCoreAsync(client, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _launchLock.Release();
        }
    }

    private async Task<(string? TransportId, bool Launched)> EnsureReceiverAppCoreAsync(ChromecastClient client, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var appId = config.UseUnstableReceiver ? UnstableReceiverAppId : StableReceiverAppId;

        var running = client.ChromecastStatus?.Applications?.FirstOrDefault(a => a.AppId == appId);
        if (running is not null && running.TransportId == _appTransportId)
        {
            return (_appTransportId, false);
        }

        // SharpCaster's request/response matching has no built-in timeout - a response that never
        // arrives would otherwise hang this call forever with no log output.
        var launchTask = client.LaunchApplicationAsync(appId, joinExistingApplicationSession: true);
        var timeoutTask = Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
        var completed = await Task.WhenAny(launchTask, timeoutTask).ConfigureAwait(false);
        if (completed == timeoutTask)
        {
            _logger.LogWarning("Timed out launching the Jellyfin receiver on {Name}", _receiver.Name);
            InvalidateConnection();
            return (null, false);
        }

        var status = await launchTask.ConfigureAwait(false);
        var transportId = status?.Applications?.FirstOrDefault(a => a.AppId == appId)?.TransportId;
        if (transportId is null)
        {
            _logger.LogWarning("Chromecast {Name} did not report the Jellyfin receiver running after launch", _receiver.Name);
            return (null, false);
        }

        if (running is null)
        {
            _readyScreenHold.End();
            _logger.LogInformation("Launched the Jellyfin receiver on {Name}", _receiver.Name);
        }
        else
        {
            _logger.LogInformation("Joined the already-running Jellyfin receiver on {Name}", _receiver.Name);
        }

        _appTransportId = transportId;
        _receiverHasItem = true;
        Interlocked.Exchange(ref _lastReceiverEventTicks, DateTime.UtcNow.Ticks);
        client.HeartbeatChannel.AdditionalDestinationId = transportId;
        StartAppKeepAlive(client, transportId);
        return (transportId, running is null);
    }

    /// <summary>
    /// Adds items to the queue of whatever is already casting ("PlayNext"/"PlayLast" from
    /// <see cref="PlayCommand"/>) - unlike a fresh <see cref="PlayCommand.PlayNow"/>, this must
    /// reuse the existing connection/app instance rather than relaunching, since the receiver
    /// keeps its own internal queue that a relaunch would destroy along with whatever was
    /// currently playing.
    /// </summary>
    private Task SendQueueCommandAsync(PlayRequest command, List<BaseItemDto> items)
    {
        if (_connectSdkChannel is null || _appTransportId is null || _mintedAccessToken is null)
        {
            _logger.LogWarning(
                "Chromecast {Name} received a {Command} queue command with nothing currently casting - ignoring",
                _receiver.Name,
                command.PlayCommand);
            return Task.CompletedTask;
        }

        var receiverCommand = command.PlayCommand == PlayCommand.PlayNext ? "PlayNext" : "PlayLast";
        _logger.LogInformation("Adding {Count} item(s) to the Chromecast queue ({Command}) on {DeviceName}", items.Count, receiverCommand, _receiver.Name);

        lock (_tracksLock)
        {
            // The receiver adds PlayNext items at the end of its queue as well.
            _queue.Append(items.Select(i => i.Id));
        }

        // Nothing starts playing here, so a start index has no meaning.
        var options = BuildPlayNowOptions(items, command);
        options.StartIndex = null;
        return SendItemsAsync(_connectSdkChannel, receiverCommand, _mintedTokenUserId, _mintedAccessToken, options, SplitItems(options), _appTransportId);
    }

    internal static IReadOnlyList<(int Start, int Count)> SplitItems(PlayNowOptions options)
        => QueueBatches.Split(options.Items.Select(i => Encoding.UTF8.GetByteCount(i.GetRawText())).ToList(), options.StartIndex ?? 0);

    /// <summary>
    /// Sends a play or queue command, spread over several messages when the list is long: the
    /// Chromecast closes the connection on a message over 64 KB. The receiver adds PlayLast (and
    /// PlayNext) items at the end of its queue, so the order is kept.
    /// </summary>
    private async Task SendItemsAsync(ConnectSdkChannel channel, string command, Guid userId, string accessToken, PlayNowOptions options, IReadOnlyList<(int Start, int Count)> batches, string transportId)
    {
        foreach (var batch in GetMessages(options, batches))
        {
            await channel.SendCommandAsync(command, userId, accessToken, _serverAddress, _receiver.Name, batch, transportId).ConfigureAwait(false);
            command = "PlayLast";
        }
    }

    /// <summary>The options of each message: the first starts playback, the others only add items.</summary>
    internal static IEnumerable<PlayNowOptions> GetMessages(PlayNowOptions options, IReadOnlyList<(int Start, int Count)> batches)
    {
        for (var i = 0; i < batches.Count; i++)
        {
            var (start, count) = batches[i];
            var items = options.Items.Skip(start).Take(count).ToList();
            if (i > 0)
            {
                yield return new PlayNowOptions { Items = items };
                continue;
            }

            var startIndex = (options.StartIndex ?? 0) - start;
            yield return new PlayNowOptions
            {
                Items = items,
                StartIndex = startIndex <= 0 ? null : startIndex,
                StartPositionTicks = options.StartPositionTicks,
                MediaSourceId = options.MediaSourceId,
                AudioStreamIndex = options.AudioStreamIndex,
                SubtitleStreamIndex = options.SubtitleStreamIndex
            };
        }
    }

    internal static PlayNowOptions BuildPlayNowOptions(List<BaseItemDto> items, PlayRequest command)
    {
        var startIndex = GetStartIndex(command, items.Count);

        return new PlayNowOptions
        {
            // PascalCase, matching Jellyfin's normal API casing - see the XML doc on
            // PlayNowOptions.Items for why this must not go through the envelope's camelCase
            // serializer options.
            Items = items.Select(item => JsonSerializer.SerializeToElement(ToStub(item), ApiJsonOptions)).ToList(),
            StartIndex = startIndex == 0 ? null : startIndex,
            StartPositionTicks = command.StartPositionTicks,
            MediaSourceId = ResolveMediaSourceId(items[startIndex], command.MediaSourceId, command.AudioStreamIndex, command.SubtitleStreamIndex),
            AudioStreamIndex = command.AudioStreamIndex,
            SubtitleStreamIndex = command.SubtitleStreamIndex
        };
    }

    /// <summary>
    /// The same few fields jellyfin-web's Chrome sender sends. The receiver looks up the item by its
    /// id before playing it (<c>onStopPlayerBeforePlaybackDone</c>); full items made the message for
    /// an album larger than a Chromecast accepts.
    /// </summary>
    private static object ToStub(BaseItemDto item) => new
    {
        item.Id,
        item.ServerId,
        item.Name,
        item.Type,
        item.MediaType,
        item.IsFolder
    };

    /// <summary>
    /// Jellyfin's PlaybackInfo only honors a requested audio/subtitle stream index when the same
    /// request also names the media source (MediaInfoHelper.SetDeviceSpecificData); otherwise it
    /// silently falls back to the item's default or remembered selection. Clients casting from the
    /// item page often send the indices without a media source id, so fill in the item's first
    /// source whenever an index was actually requested.
    /// </summary>
    internal static string? ResolveMediaSourceId(BaseItemDto item, string? mediaSourceId, int? audioStreamIndex, int? subtitleStreamIndex)
    {
        if (!string.IsNullOrEmpty(mediaSourceId) || (audioStreamIndex is null && subtitleStreamIndex is null))
        {
            return mediaSourceId;
        }

        return item.MediaSources?.FirstOrDefault()?.Id ?? item.Id.ToString("N", CultureInfo.InvariantCulture);
    }

    private async Task SendPlaystateCommand(PlaystateRequest? command, CancellationToken cancellationToken)
    {
        if (command is null || _connectSdkChannel is null || _mintedAccessToken is null)
        {
            return;
        }

        try
        {
            switch (command.Command)
            {
                case PlaystateCommand.Stop:
                    // The receiver returns to its "ready" screen on its own. It stays open (and the
                    // token stays valid - its backdrop rotation still uses it) until the client
                    // disconnects; see OnRemoteControlEndedAsync.
                    if (_ignoreNextStop)
                    {
                        _ignoreNextStop = false;
                        _logger.LogInformation("Ignoring the Stop the app sends when its player page closes after transferring playback to {Name}", _receiver.Name);
                        break;
                    }

                    ForgetPlayRequests();
                    await ReleaseReadyScreenAsync().ConfigureAwait(false);
                    await SendReceiverCommandAsync("Stop", null).ConfigureAwait(false);
                    break;
                case PlaystateCommand.Pause:
                    await SendReceiverCommandAsync("Pause", null).ConfigureAwait(false);
                    break;
                case PlaystateCommand.Unpause:
                    await SendReceiverCommandAsync("Unpause", null).ConfigureAwait(false);
                    break;
                case PlaystateCommand.PlayPause:
                    await SendReceiverCommandAsync("PlayPause", null).ConfigureAwait(false);
                    break;
                case PlaystateCommand.Seek:
                    _segmentSkip.Seeking(command.SeekPositionTicks ?? 0);
                    await SendReceiverCommandAsync("Seek", new SeekOptions { Position = (command.SeekPositionTicks ?? 0) / 10_000_000d }).ConfigureAwait(false);
                    break;
                case PlaystateCommand.NextTrack:
                    await PrepareNextTrackAsync().ConfigureAwait(false);
                    await SendReceiverCommandAsync("NextTrack", null).ConfigureAwait(false);
                    break;
                case PlaystateCommand.PreviousTrack:
                    await SendReceiverCommandAsync("PreviousTrack", null).ConfigureAwait(false);
                    break;
                default:
                    _logger.LogDebug("Playstate command {Command} is not supported for Chromecast sessions", command.Command);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending playstate command {Command} to Chromecast {Name}", command.Command, _receiver.Name);
            InvalidateConnection();
        }
    }

    /// <summary>
    /// Gets the device id of this Chromecast's Jellyfin session.
    /// </summary>
    public string DeviceId => _session.DeviceId;

    /// <summary>
    /// Gets the name this Chromecast is shown under in Jellyfin (custom name, or prefix + own name).
    /// </summary>
    public string DisplayName => _session.DeviceName;

    /// <summary>
    /// Gets the name the Chromecast itself reports.
    /// </summary>
    public string ReceiverName => _receiver.Name;

    /// <summary>
    /// Gets the Chromecast's model name.
    /// </summary>
    public string Model => _receiver.Model;

    /// <summary>
    /// Gets the Chromecast's network address.
    /// </summary>
    public string Host => _receiver.DeviceUri.Host;

    /// <summary>
    /// Gets the Chromecast's cast port.
    /// </summary>
    public int Port => _receiver.Port;

    /// <summary>
    /// Gets a value indicating whether the Chromecast answered a recent discovery scan.
    /// </summary>
    public bool IsOnline => !_disposed && !_stale;

    /// <summary>
    /// Gets a value indicating whether the Jellyfin receiver is currently open on the Chromecast.
    /// </summary>
    public bool IsReceiverOpen => _appTransportId is not null;

    /// <summary>
    /// Gets the name of what is playing, if anything.
    /// </summary>
    public string? NowPlaying => _session.NowPlayingItem?.Name;

    /// <summary>
    /// Gets a value indicating whether an admin hid this Chromecast in the plugin settings.
    /// </summary>
    public bool IsHidden => (Plugin.Instance?.Configuration.DeviceSettings ?? []).Any(d => d.Hidden && string.Equals(d.DeviceId, DeviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Called when a Jellyfin client of <paramref name="userId"/> connects to a remote player and
    /// this Chromecast is the best guess for which one (see <see cref="RemoteControlListener"/>).
    /// Opens the receiver's "ready" screen so the TV reacts to the connect itself.
    /// </summary>
    /// <param name="userId">The user whose client connected.</param>
    /// <returns>A task that completes once the receiver is open, or the attempt failed.</returns>
    public async Task OnRemoteControlStartedAsync(Guid userId)
    {
        if (_disposed)
        {
            return;
        }

        // The connect is only confirmed 1.5 s after the client subscribed (dashboard check), so a
        // Play pressed right after connecting can already be on its way. The user is then using
        // this Chromecast and the ready screen would only get in the way.
        var startedAt = DateTime.UtcNow;
        bool CommandArrivedSince(DateTime time) => new DateTime(Interlocked.Read(ref _lastCommandTicks), DateTimeKind.Utc) >= time;
        if (CommandArrivedSince(startedAt - TimeSpan.FromSeconds(5)))
        {
            return;
        }

        Interlocked.Increment(ref _castGeneration);
        MarkActivity();

        try
        {
            await EnsureAliveAsync().ConfigureAwait(false);
            if (_appTransportId is not null || CommandArrivedSince(startedAt))
            {
                // Already open and answering - leave whatever it is showing alone.
                return;
            }

            var client = await EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);
            if (client is null || _connectSdkChannel is null)
            {
                return;
            }

            var (accessToken, user) = await GetAccessTokenAsync(GetCastUser(GetCastAs(userId)?.UserId ?? Guid.Empty, userId), CancellationToken.None).ConfigureAwait(false);
            if (accessToken is null || user is null)
            {
                return;
            }

            var (transportId, launched) = await EnsureReceiverAppAsync(client, CancellationToken.None).ConfigureAwait(false);
            if (transportId is null || CommandArrivedSince(startedAt))
            {
                return;
            }

            if (launched)
            {
                _openedOnConnectFor = userId;
                _logger.LogInformation("Opened the ready screen on {Name} because {User} connected to a remote player", _receiver.Name, user.Username);
            }

            await _connectSdkChannel.SendCommandAsync("Identify", user.Id, accessToken, _serverAddress, _receiver.Name, null, transportId).ConfigureAwait(false);
            if (launched)
            {
                // Freshly opened on the ready screen: nothing is loaded, so the idle close applies.
                _receiverHasItem = false;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error opening the ready screen on Chromecast {Name}", _receiver.Name);
            InvalidateConnection();
        }
    }

    /// <summary>
    /// Shows the receiver's "ready" screen so an admin can check from the settings page that this
    /// Chromecast is reachable. If the receiver had to be opened for it, it closes again shortly
    /// after unless someone starts using it.
    /// </summary>
    /// <returns>Whether the Chromecast responded.</returns>
    public async Task<bool> TestAsync()
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            await EnsureAliveAsync().ConfigureAwait(false);
            if (IsReceiverOpen)
            {
                await SendReceiverCommandAsync("Identify", null).ConfigureAwait(false);
                return true;
            }

            var generation = Interlocked.Increment(ref _castGeneration);
            MarkActivity();

            var client = await EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);
            if (client is null || _connectSdkChannel is null)
            {
                return false;
            }

            var (accessToken, user) = await GetAccessTokenAsync(null, CancellationToken.None).ConfigureAwait(false);
            if (accessToken is null || user is null)
            {
                return false;
            }

            var (transportId, _) = await EnsureReceiverAppAsync(client, CancellationToken.None).ConfigureAwait(false);
            if (transportId is null)
            {
                return false;
            }

            await _connectSdkChannel.SendCommandAsync("Identify", user.Id, accessToken, _serverAddress, _receiver.Name, null, transportId).ConfigureAwait(false);
            _ = CloseAfterTestAsync(generation);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error testing Chromecast {Name}", _receiver.Name);
            InvalidateConnection();
            return false;
        }
    }

    private async Task CloseAfterTestAsync(int generation)
    {
        await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        if (generation == Volatile.Read(ref _castGeneration))
        {
            await CloseReceiverAppAsync().ConfigureAwait(false);
        }
    }

    private Task CloseIfOpenedOnConnectForAsync(Guid userId)
    {
        if (_openedOnConnectFor != userId || userId == Guid.Empty)
        {
            return Task.CompletedTask;
        }

        _openedOnConnectFor = Guid.Empty;
        _logger.LogInformation("{Name} was opened on a connect guess but another Chromecast was chosen, closing it", _receiver.Name);
        return CloseReceiverAppAsync();
    }

    private void RememberAsLastTarget(Guid userId)
    {
        var plugin = Plugin.Instance;
        if (plugin is null)
        {
            return;
        }

        lock (LastTargetLock)
        {
            var targets = plugin.Configuration.LastCastTargets ?? [];
            if (targets.Any(t => t.UserId == userId && t.DeviceId == DeviceId))
            {
                return;
            }

            plugin.Configuration.LastCastTargets = targets
                .Where(t => t.UserId != userId)
                .Append(new LastCastTarget { UserId = userId, DeviceId = DeviceId })
                .ToArray();
            plugin.SaveConfiguration();
        }
    }

    /// <summary>
    /// Called when a Jellyfin client of <paramref name="userId"/> disconnects from its remote
    /// player (see <see cref="RemoteControlListener"/>). Closes the receiver if that user was the
    /// one controlling this Chromecast.
    /// </summary>
    /// <param name="userId">The user whose client disconnected.</param>
    /// <returns>A task that completes once the receiver is closed or left alone.</returns>
    public async Task OnRemoteControlEndedAsync(Guid userId)
    {
        if (_disposed || _appTransportId is null || (userId != _lastControllingUserId && userId != _openedOnConnectFor))
        {
            return;
        }

        _openedOnConnectFor = Guid.Empty;

        _logger.LogInformation("Controlling client disconnected from {Name}, closing the Jellyfin receiver", _receiver.Name);
        try
        {
            await SendReceiverCommandAsync("Stop", null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error stopping playback on {Name} before closing", _receiver.Name);
        }

        await CloseReceiverAppAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Closes the Jellyfin receiver so the TV returns to its normal screen.
    /// The receiver disables CAF's idle timeout and only exits once every sender disconnects, and
    /// this plugin's own heartbeat/keep-alive would otherwise keep it on screen indefinitely.
    /// </summary>
    private async Task CloseReceiverAppAsync()
    {
        try
        {
            await CloseReceiverAppCoreAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error closing the Jellyfin receiver on {Name}", _receiver.Name);
        }
    }

    private async Task CloseReceiverAppCoreAsync()
    {
        _closingReceiver = true;
        try
        {
            await CloseReceiverAppInnerAsync().ConfigureAwait(false);
        }
        finally
        {
            _closingReceiver = false;
        }
    }

    private async Task CloseReceiverAppInnerAsync()
    {
        var generation = Interlocked.Increment(ref _castGeneration);
        var client = _client;
        if (client is null)
        {
            await RevokeAccessTokenAsync().ConfigureAwait(false);
            return;
        }

        // Let the receiver report the stop to Jellyfin (with the token we're about to revoke).
        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

        // A new cast arrived in the meantime - it owns the receiver now.
        if (generation != Volatile.Read(ref _castGeneration) || !ReferenceEquals(_client, client))
        {
            return;
        }

        var appId = (Plugin.Instance?.Configuration ?? new PluginConfiguration()).UseUnstableReceiver ? UnstableReceiverAppId : StableReceiverAppId;
        if (client.ChromecastStatus?.Application?.AppId == appId)
        {
            try
            {
                // No built-in timeout on SharpCaster requests; the device may also just drop the
                // connection once the app is gone instead of answering.
                await client.ReceiverChannel.StopApplication().WithTimeoutAsync(CastTimeout.Command, "Closing the receiver").ConfigureAwait(false);
                _logger.LogInformation("Closed the Jellyfin receiver on {Name}", _receiver.Name);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error closing the Jellyfin receiver on {Name}", _receiver.Name);
            }
        }

        if (ReferenceEquals(_client, client))
        {
            client.Disconnected -= OnClientDisconnected;
            InvalidateConnection();
            try
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disconnecting from Chromecast {Name}", _receiver.Name);
            }
        }

        await RevokeAccessTokenAsync().ConfigureAwait(false);
    }

    private Task SendReceiverCommandAsync(string command, object? options)
    {
        if (_connectSdkChannel is null || _mintedAccessToken is null || _appTransportId is null)
        {
            return Task.CompletedTask;
        }

        return _connectSdkChannel.SendCommandAsync(command, _mintedTokenUserId, _mintedAccessToken, _serverAddress, _receiver.Name, options, _appTransportId);
    }

    private Task SendGeneralCommand(GeneralCommand? command, Guid castAsUserId, CancellationToken cancellationToken)
    {
        if (command is null)
        {
            return Task.CompletedTask;
        }

        if (command.Name == GeneralCommandType.DisplayContent)
        {
            return DisplayContentAsync(command, castAsUserId, cancellationToken);
        }

        // Every Jellyfin sender (jellyfin-web's remote control, the mobile/TV apps' subtitle and
        // audio track pickers) sends these as a GeneralCommand with Arguments["Index"], mirroring
        // sessionPlayer.js's setSubtitleStreamIndex/setAudioStreamIndex. The receiver's own
        // CommandHandler supports both ("SetAudioStreamIndex"/"SetSubtitleStreamIndex" in
        // commandHandler.ts), expecting an options payload shaped like { index: <int> } (see
        // SetIndexRequest in the receiver's types/global.d.ts - lowercase "index", NOT the same
        // PascalCase-then-camelCased shape PlayNowOptions uses) - without this, switching
        // subtitles/audio tracks after a cast has already started was a silent no-op.
        if (command.Name is GeneralCommandType.SetSubtitleStreamIndex or GeneralCommandType.SetAudioStreamIndex)
        {
            if (command.Arguments.TryGetValue("Index", out var indexStr) && int.TryParse(indexStr, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var index))
            {
                if (command.Name == GeneralCommandType.SetSubtitleStreamIndex && index >= SubtitleTiming.FirstChoiceIndex)
                {
                    ChangeSubtitleTiming(index);
                    return Task.CompletedTask;
                }

                var receiverCommand = command.Name == GeneralCommandType.SetSubtitleStreamIndex ? "SetSubtitleStreamIndex" : "SetAudioStreamIndex";
                return ChangeTrackAsync(receiverCommand, index);
            }

            return Task.CompletedTask;
        }

        // Volume/mute are explicitly *not* implemented by the receiver's own command handler
        // ("implemented on the sender" per its own source) - Chrome's sender handles these via
        // the standard CastV2 receiver channel instead of the connectsdk namespace, so this
        // mirrors that rather than sending a receiver command that would be a no-op.
        if (_client is null)
        {
            return Task.CompletedTask;
        }

        var client = _client;
        var currentVolume = client.ChromecastStatus?.Volume?.Level ?? 0.5;
        var isMuted = client.ChromecastStatus?.Volume?.Muted ?? false;

        switch (command.Name)
        {
            case GeneralCommandType.VolumeUp:
                return SetVolumeAsync(client, () => client.ReceiverChannel.SetVolume(Math.Clamp(currentVolume + 0.05, 0, 1)));
            case GeneralCommandType.VolumeDown:
                return SetVolumeAsync(client, () => client.ReceiverChannel.SetVolume(Math.Clamp(currentVolume - 0.05, 0, 1)));
            case GeneralCommandType.Mute:
                return SetVolumeAsync(client, () => client.ReceiverChannel.SetMute(true));
            case GeneralCommandType.Unmute:
                return SetVolumeAsync(client, () => client.ReceiverChannel.SetMute(false));
            case GeneralCommandType.ToggleMute:
                return SetVolumeAsync(client, () => client.ReceiverChannel.SetMute(!isMuted));
            case GeneralCommandType.SetVolume:
                if (command.Arguments.TryGetValue("Volume", out var volStr)
                    && double.TryParse(volStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var vol))
                {
                    return SetVolumeAsync(client, () => client.ReceiverChannel.SetVolume(Math.Clamp(vol / 100d, 0, 1)));
                }

                return Task.CompletedTask;
            default:
                return Task.CompletedTask;
        }
    }

    private async Task ChangeTrackAsync(string receiverCommand, int index)
    {
        TrackState current;
        lock (_tracksLock)
        {
            current = _tracks;
        }

        // Another audio track always reloads the stream; a subtitle only when one is burned in.
        // (A hold without a reload would last until its limit, and could repeat a movie that
        // ends in that time.)
        if (receiverCommand == "SetAudioStreamIndex"
            || SubtitleChangeReloads(current.Subtitle, index, GetMediaStreams(current.ItemId, current.MediaSourceId)))
        {
            _streamReload = new StreamReload(receiverCommand, index, StreamReloadRetries);
            await HoldReadyScreenAsync().ConfigureAwait(false);
        }

        await SendReceiverCommandAsync(receiverCommand, new SetIndexOptions { Index = index }).ConfigureAwait(false);
    }

    /// <summary>
    /// Handles a timing choice from the subtitle menu (see <see cref="SubtitleTiming"/>). The
    /// receiver only downloads the subtitle file when it loads a stream, so the stream is reloaded
    /// where it is, by "changing" to the audio track already playing.
    /// </summary>
    private void ChangeSubtitleTiming(int choice)
    {
        TrackState current;
        lock (_tracksLock)
        {
            current = _tracks;
        }

        var streams = GetMediaStreams(current.ItemId, current.MediaSourceId);
        var mediaSourceId = current.MediaSourceId ?? current.ItemId.ToString("N", CultureInfo.InvariantCulture);
        if (current.Subtitle is not { } subtitle
            || !SubtitleTiming.CanMove(streams, subtitle)
            || SubtitleTiming.Apply(choice, SubtitleTiming.GetOffset(mediaSourceId, subtitle)) is not { } offset)
        {
            return;
        }

        SubtitleTiming.SetOffset(mediaSourceId, subtitle, offset);
        UpdateSubtitleTimingMenu();
        _logger.LogInformation("Subtitle timing on {Name}: track {Index} is now {Offset}", _receiver.Name, subtitle, SubtitleTiming.Describe(offset));

        // Not awaited: the app's request stays open until this returns, and its next one waits for it.
        _ = ReloadForSubtitleTimingAsync(current.ItemId, offset, Interlocked.Increment(ref _subtitleTimingGeneration));
    }

    private async Task ReloadForSubtitleTimingAsync(Guid itemId, int offset, int generation)
    {
        try
        {
            // Several choices in a row (to add them up) make one reload. And a stream that is still
            // loading must start first: the receiver reloads at its current position, which is 0
            // until then.
            var giveUpAt = DateTime.UtcNow + TimeSpan.FromSeconds(45);
            int? audio;
            bool playing;
            do
            {
                await Task.Delay(SubtitleTimingDelay).ConfigureAwait(false);
                lock (_tracksLock)
                {
                    if (generation != Volatile.Read(ref _subtitleTimingGeneration) || _tracks.ItemId != itemId || DateTime.UtcNow > giveUpAt)
                    {
                        return;
                    }

                    playing = _startedItemId == itemId && _streamReload is null && _receiverHasItem;
                    audio = _tracks.Audio ?? GetMediaStreams(itemId, _tracks.MediaSourceId).FirstOrDefault(s => s.Type == MediaStreamType.Audio)?.Index;
                }
            }
            while (!playing);

            if (audio is null)
            {
                return;
            }

            NotifyUser(_lastControllingUserId, offset == 0 ? "Subtitles are back to their normal timing." : $"Subtitles now appear {SubtitleTiming.Describe(offset)}.", always: true);
            await ChangeTrackAsync("SetAudioStreamIndex", audio.Value).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error reloading the subtitles on Chromecast {Name}", _receiver.Name);
        }
    }

    /// <summary>
    /// Keeps the timing choices in the subtitle menu in line with the active subtitle. Jellyfin
    /// fills in the session's item from the library, so this runs after every status report.
    /// </summary>
    private void UpdateSubtitleTimingMenu()
    {
        if (_session.NowPlayingItem is not { MediaStreams: { } streams } item)
        {
            return;
        }

        var enabled = Plugin.Instance?.Configuration.SubtitleTimingMenu ?? false;
        var active = enabled ? _session.PlayState?.SubtitleStreamIndex : null;
        var updated = SubtitleTiming.AddChoices(streams, active, active is { } index ? SubtitleTiming.GetOffset(_session.PlayState?.MediaSourceId, index) : 0);
        if (!updated.Select(s => (s.Index, s.Title)).SequenceEqual(streams.Select(s => (s.Index, s.Title))))
        {
            item.MediaStreams = updated;
        }
    }

    /// <summary>The items in the play queue, in order, as far as this plugin knows.</summary>
    internal Guid[] GetQueue()
    {
        lock (_tracksLock)
        {
            return _queue.ToArray();
        }
    }

    private IEnumerable<CastAsUserController> CastAsEntries
        => _sessionManager.Sessions
            .SelectMany(s => s.SessionControllers)
            .OfType<CastAsUserController>()
            .Where(c => string.Equals(c.ChromecastDeviceId, DeviceId, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Shows what is playing on the entry of the user it plays as, and nothing on the others.
    /// </summary>
    private void MirrorToCastAsEntries()
    {
        var castUserId = _appTransportId is not null && _mintedAccessToken is not null ? _mintedTokenUserId : Guid.Empty;
        foreach (var entry in CastAsEntries)
        {
            CastAsUserController.Mirror(entry.UserId == castUserId ? _session : null, entry.Session);
        }
    }

    /// <summary>Sends a track change again after the receiver failed to load its stream.</summary>
    /// <returns>Whether it was sent again; false when there is none or it keeps failing.</returns>
    private async Task<bool> RetryStreamReloadAsync()
    {
        if (_streamReload is not { RetriesLeft: > 0 } failed)
        {
            return false;
        }

        var retry = failed with { RetriesLeft = failed.RetriesLeft - 1 };
        _streamReload = retry;
        await Task.Delay(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);

        // Unless something else was started or stopped in the meantime.
        if (ReferenceEquals(_streamReload, retry))
        {
            _logger.LogInformation("{Name} could not reload the stream for the track change, trying again", _receiver.Name);
            await SendReceiverCommandAsync(retry.Command, new SetIndexOptions { Index = retry.Index }).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Whether switching between these subtitle tracks makes the receiver reload the stream: text
    /// subtitles are separate files it can just show or hide, image subtitles are burned in.
    /// </summary>
    internal static bool SubtitleChangeReloads(int? from, int to, IReadOnlyList<MediaStream> streams)
        => streams.Any(s => s.Type == MediaStreamType.Subtitle && (s.Index == from || s.Index == to) && !s.IsTextSubtitleStream);

    private Task SetRepeatModeAsync(string mode)
        => SendReceiverCommandAsync("SetRepeatMode", new SetRepeatModeOptions { RepeatMode = mode });

    /// <summary>
    /// Call right before a command that replaces the stream that is playing; see
    /// <see cref="ReadyScreenHold"/>.
    /// </summary>
    private Task HoldReadyScreenAsync()
    {
        _readyScreenHold.Begin(DateTime.UtcNow);
        return SetRepeatModeAsync("RepeatAll");
    }

    private Task ReleaseReadyScreenAsync()
        => _readyScreenHold.End() ? SetRepeatModeAsync("RepeatNone") : Task.CompletedTask;

    /// <summary>
    /// The next item is loaded with whatever tracks are remembered for it at that moment, so set
    /// those first, and start on its subtitles.
    /// </summary>
    private async Task PrepareNextTrackAsync()
    {
        TrackState current;
        Guid? next;
        lock (_tracksLock)
        {
            current = _tracks;
            next = _queue.NextAfter(current.ItemId);
        }

        // Nothing follows: the receiver ignores NextTrack.
        if (next is not { } nextItemId)
        {
            return;
        }

        _streamReload = null;
        RememberTracksForNextItem(current, nextItemId);
        _subtitlePrefetcher.Prefetch(nextItemId, urgent: true);
        await HoldReadyScreenAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The queue the receiver will have after a PlayNow with these items. Given a single episode
    /// it adds the episodes after it by itself (<c>translateRequestedItems</c>) when the user has
    /// "play next episode automatically" on.
    /// </summary>
    private List<Guid> GetReceiverQueue(List<BaseItemDto> items, User user)
    {
        var queue = items.Select(i => i.Id).ToList();
        try
        {
            if (queue.Count == 1
                && user.EnableNextEpisodeAutoPlay
                && _libraryManager.GetItemById(queue[0]) is Episode { Series: { } series })
            {
                var episodes = series.GetEpisodes(user, new DtoOptions(false) { EnableImages = false }, false)
                    .Where(e => !e.IsVirtualItem)
                    .Select(e => e.Id)
                    .SkipWhile(id => id != queue[0])
                    .ToList();
                if (episodes.Count > 0)
                {
                    return episodes;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not determine which episodes follow on Chromecast {Name}", _receiver.Name);
        }

        return queue;
    }

    private async Task SetVolumeAsync(ChromecastClient client, Func<Task> change)
    {
        try
        {
            await change().WithTimeoutAsync(CastTimeout.Command, "A volume change").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error changing the volume on Chromecast {Name}", _receiver.Name);
            HandleConnectionLost(client, "a volume command failed");
        }
    }

    /// <summary>
    /// Jellyfin clients send DisplayContent whenever an item page is opened while connected to a
    /// remote player ("display mirroring", on by default). Connecting to a cast target itself sends
    /// nothing to the server, so this is the earliest signal available: it starts (or joins) the
    /// receiver so it shows the item and does its bitrate measurement while the user is still
    /// browsing, instead of all of that happening after Play is pressed.
    /// </summary>
    private async Task DisplayContentAsync(GeneralCommand command, Guid castAsUserId, CancellationToken cancellationToken)
    {
        if (!command.Arguments.TryGetValue("ItemId", out var itemId) || string.IsNullOrEmpty(itemId))
        {
            return;
        }

        Interlocked.Increment(ref _castGeneration);

        // Likely to be played next; not while something plays (browsing then, not choosing).
        if (_session.NowPlayingItem is null && Guid.TryParse(itemId, out var displayedItemId))
        {
            PrefetchSubtitles(displayedItemId, browsing: true);
        }

        try
        {
            // The user navigated, so the app's player page (if it was open) is closed: any Stop
            // from here on is deliberate.
            _ignoreNextStop = false;

            await EnsureAliveAsync().ConfigureAwait(false);

            // The receiver ignores this while something plays, but would take over the token that
            // comes with it - and report the rest of that item as watched by whoever is browsing.
            if (_appTransportId is not null && _receiverHasItem && _session.NowPlayingItem is not null)
            {
                return;
            }

            var client = await EnsureConnectedAsync(cancellationToken).ConfigureAwait(false);
            if (client is null || _connectSdkChannel is null)
            {
                return;
            }

            var user = GetCastUser(castAsUserId, command.ControllingUserId);
            var (accessToken, controllingUser) = await GetAccessTokenAsync(user, cancellationToken).ConfigureAwait(false);
            if (accessToken is null || controllingUser is null)
            {
                return;
            }

            var (transportId, launched) = await EnsureReceiverAppAsync(client, cancellationToken).ConfigureAwait(false);
            if (transportId is null)
            {
                return;
            }

            if (launched)
            {
                _receiverHasItem = false;
            }

            // The receiver ignores this while it's playing something, so it's safe to forward always.
            await _connectSdkChannel.SendCommandAsync("DisplayContent", controllingUser.Id, accessToken, _serverAddress, _receiver.Name, new DisplayContentOptions { ItemId = itemId }, transportId).ConfigureAwait(false);

            // Ignored while playing, so don't arm the back-to-ready-screen timer then - it would go
            // off mid-cast. (From the saffsd fork, d62d16e.)
            if (_receiverHasItem)
            {
                return;
            }

            _detailsShownAt = DateTime.UtcNow;
            _showingDetails = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error sending DisplayContent to Chromecast {Name}", _receiver.Name);
            InvalidateConnection();
        }
    }

    /// <summary>
    /// The device id Jellyfin's receiver gives itself: JavaScript's <c>btoa(receiverName)</c>, which
    /// encodes the name as Latin-1. Names btoa can't encode fall back to an id of our own.
    /// </summary>
    private string GetReceiverDeviceId() => GetReceiverDeviceId(_receiver.Name) ?? "chromecast-receiver-" + _session.DeviceId;

    /// <summary>JavaScript's <c>btoa(name)</c>, or null where btoa would throw (characters beyond Latin-1).</summary>
    internal static string? GetReceiverDeviceId(string name)
        => name.All(c => c <= 0xFF) ? Convert.ToBase64String(System.Text.Encoding.Latin1.GetBytes(name)) : null;

    private async Task<(string? AccessToken, User? User)> GetAccessTokenAsync(User? user, CancellationToken cancellationToken)
    {
        user ??= _userManager.GetUsers().FirstOrDefault(u => u.HasPermission(PermissionKind.IsAdministrator));
        if (user is null)
        {
            _logger.LogError("Cannot cast: no controlling user and no administrator fallback available");
            return (null, null);
        }

        // Reuse the live token: minting another for the same device id makes Jellyfin log out the
        // previous one, which kills whatever the receiver is still streaming with it.
        if (_mintedAccessToken is not null && _mintedTokenUserId == user.Id)
        {
            return (_mintedAccessToken, user);
        }

        // The Chromecast changes hands: sign the previous user out. Before signing the next one
        // in, because Jellyfin ends every session of the device when one of its tokens goes.
        await RevokeAccessTokenAsync().ConfigureAwait(false);

        // AuthenticateDirect mints a real, correctly-scoped session token for this user without a
        // password - the receiver needs its own token because it makes its own API calls
        // (PlaybackInfo negotiation, playback reporting) as a genuine authenticated Jellyfin
        // client, just like the receiver does when launched by a Chrome sender.
        MediaBrowser.Controller.Authentication.AuthenticationResult authResult;
        try
        {
            authResult = await _sessionManager.AuthenticateDirect(new AuthenticationRequest
            {
                UserId = user.Id,
                Username = user.Username,
                // Sign in under the identity the receiver itself will report (client "Chromecast",
                // device id btoa(receiverName)), so Jellyfin keeps one session for the cast instead
                // of one for this token plus one for the receiver using it.
                App = "Chromecast",
                AppVersion = _appHost.ApplicationVersionString,
                DeviceId = GetReceiverDeviceId(),
                DeviceName = _receiver.Name
            }).ConfigureAwait(false);
        }
        catch (MediaBrowser.Controller.Net.SecurityException ex)
        {
            // Most likely "User is at their maximum number of sessions": every cast signs the
            // Chromecast in as the casting user, which counts against that user's session limit.
            _logger.LogError(
                "Cannot cast to {Name} as {User}: {Reason} If this user has a simultaneous session limit (Dashboard > Users), raise it or set it to 0 - each cast needs up to 2 extra sessions.",
                _receiver.Name,
                user.Username,
                ex.Message);
            var sender = _lastControllingUserId == Guid.Empty ? user.Id : _lastControllingUserId;
            var account = sender == user.Id ? "your account" : user.Username + "'s account";
            NotifyUser(sender, $"Casting isn't possible right now: {account} has reached its limit of simultaneous sessions. Ask the server admin to raise it.");
            return (null, null);
        }

        _mintedAccessToken = authResult.AccessToken;
        ReceiverReports.AddToken(authResult.AccessToken, _serverReports);
        _mintedTokenUserId = user.Id;
        return (authResult.AccessToken, user);
    }

    private async Task RevokeAccessTokenAsync()
    {
        var token = _mintedAccessToken;
        _mintedAccessToken = null;

        if (token is null)
        {
            return;
        }

        ReceiverReports.RemoveToken(token);
        try
        {
            await _sessionManager.Logout(token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error revoking Chromecast receiver access token (it may already be gone)");
        }
    }

    private async Task<ChromecastClient?> EnsureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_client is not null)
        {
            return _client;
        }

        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                return _client;
            }

            // The parameterless ChromecastClient() constructor passes a null logger through to
            // every built-in channel (ConnectionChannel, HeartbeatChannel, ReceiverChannel, ...),
            // silencing all of SharpCaster's own diagnostics - including exactly the heartbeat
            // ping/pong/timeout logging needed to debug the connection-longevity issue in
            // CLAUDE.md. Pass a real logger.
            var client = new ChromecastClient(new VerboseGatedLogger<ChromecastClient>(_loggerFactory.CreateLogger<ChromecastClient>(), routineInfoIsVerbose: true));

            var connectSdkChannel = new ConnectSdkChannel(new VerboseGatedLogger<ConnectSdkChannel>(_loggerFactory.CreateLogger<ConnectSdkChannel>(), routineInfoIsVerbose: false));
            client.AddChannel(connectSdkChannel);
            connectSdkChannel.StatusReceived += OnConnectSdkStatusReceived;

            try
            {
                await client.ConnectChromecast(_receiver).WithTimeoutAsync(CastTimeout.Connect, "Connecting").ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Don't leave a half-open connection behind.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await client.DisconnectAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogDebug(ex, "Error abandoning a connection attempt to {Name}", _receiver.Name);
                    }
                });
                throw;
            }

            client.Disconnected += OnClientDisconnected;

            _client = client;
            _connectSdkChannel = connectSdkChannel;
            return _client;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to connect to Chromecast {Name}", _receiver.Name);
            return null;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async void OnConnectSdkStatusReceived(object? sender, ConnectSdkStatusMessage status)
    {
        if (_disposed)
        {
            return;
        }

        var reportedItemId = Guid.Empty;
        if (status.Data is { ValueKind: JsonValueKind.Object } statusData
            && statusData.TryGetProperty("ItemId", out var reportedItem)
            && reportedItem.ValueKind == JsonValueKind.String)
        {
            Guid.TryParse(reportedItem.GetString(), out reportedItemId);
        }

        // The receiver keeps repeating the item it stopped, at position 0 (see ReceiverReports).
        // Taken at face value that put the stopped item back in the apps as if it were playing.
        // It also reports position 0 while it reloads a stream, which jumped the app's progress bar.
        if (status.Type == "playbackstart")
        {
            _stoppedItemId = Guid.Empty;
        }
        else if (status.Type is "playbackprogress" or "playstatechange" or "repeatmodechange" or "volumechange"
            && reportedItemId != Guid.Empty
            && (reportedItemId == _stoppedItemId || _streamReload is not null)
            && GetReportedPosition(status.Data) <= 0)
        {
            return;
        }

        // Only a broadcast that actually reports the loaded item may change this: the receiver
        // also blanks ItemId in its own volume broadcasts, which read as "nothing is loaded" let
        // the idle checks treat a playing session as idle. (From the saffsd fork, d62d16e.)
        if (status.Type != "playbackstop"
            && status.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("ItemId", out var itemId)
            && itemId.ValueKind == JsonValueKind.String
            && !string.IsNullOrEmpty(itemId.GetString()))
        {
            _receiverHasItem = true;
        }

        if (status.Type == "playbackstop")
        {
            _stoppedItemId = reportedItemId != Guid.Empty ? reportedItemId : _reportedItemId;

            // A stop for the previous item can arrive after the next one has started.
            if (StopsTheItemOnScreen(reportedItemId, _reportedItemId))
            {
                _receiverHasItem = false;
            }

            _ignoreNextStop = false;
        }

        if (reportedItemId != Guid.Empty)
        {
            _reportedItemId = reportedItemId;
        }

        Interlocked.Exchange(ref _lastReceiverEventTicks, DateTime.UtcNow.Ticks);
        if (_receiverHasItem)
        {
            Interlocked.Exchange(ref _lastPlayingTicks, DateTime.UtcNow.Ticks);
        }

        try
        {
            OnReceiverReported(status.Type, reportedItemId);
            switch (status.Type)
            {
                case "playbackstart":
                    _readyScreenHold.PlaybackStarted(DateTime.UtcNow);
                    _streamReload = null;
                    await HandlePlaybackStartAsync(status.Data).ConfigureAwait(false);
                    break;
                case "playbackprogress":
                case "playstatechange":
                    await HandlePlaybackProgressAsync(status.Data).ConfigureAwait(false);
                    break;
                case "playbackstop":
                    // Deliberately does NOT revoke the access token here. A "playbackstop"
                    // broadcast fires for the *current item* stopping, which also happens for a
                    // perfectly normal mid-queue transition (item N finishing right before item
                    // N+1 starts, e.g. after NextTrack) - not only when the whole cast session
                    // ends. Revoking here broke exactly that case (confirmed by testing): the
                    // token died between items, the receiver's own follow-up API calls for the
                    // next item failed with "Invalid token", and it gave up with an unhelpful
                    // empty "connectionerror" broadcast, stopping playback entirely instead of
                    // advancing. Token revocation now only happens on an explicit user Stop
                    // command, a CastV2 disconnect, or this controller being disposed - see
                    // RevokeAccessTokenAsync's other call sites.
                    await HoldReadyScreenBetweenItemsAsync().ConfigureAwait(false);
                    await HandlePlaybackStopAsync(status.Data).ConfigureAwait(false);
                    break;
                case "error":
                case "connectionerror":
                case "playbackerror":
                    // A failed PlaybackInfo request is reported as a connectionerror and then a
                    // playbackerror; the second one counts.
                    var reloading = _streamReload is not null;
                    if (reloading && (status.Type == "connectionerror" || await RetryStreamReloadAsync().ConfigureAwait(false)))
                    {
                        break;
                    }

                    _streamReload = null;
                    _logger.LogWarning("Chromecast receiver reported an error: {Message}", status.Message);
                    if (_readyScreenHold.End())
                    {
                        await SetRepeatModeAsync("RepeatNone").ConfigureAwait(false);
                        if (!reloading)
                        {
                            // The receiver would otherwise stay on its loading screen.
                            await SendReceiverCommandAsync("Identify", null).ConfigureAwait(false);
                        }
                    }

                    NotifyUser(_lastControllingUserId, $"{DisplayName} couldn't play this.");
                    break;
            }

            UpdateSubtitleTimingMenu();
            MirrorToCastAsEntries();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error handling Chromecast receiver status message ({Type})", status.Type);
        }
    }

    private static double GetReportedPosition(JsonElement? data)
        => data is { ValueKind: JsonValueKind.Object } state
            && state.TryGetProperty("PlayState", out var playState)
            && playState.ValueKind == JsonValueKind.Object
            && playState.TryGetProperty("PositionTicks", out var position)
            && position.ValueKind == JsonValueKind.Number
                ? position.GetDouble()
                : 0;

    /// <summary>
    /// An item ended and the receiver moves on to the next by itself. It shows its ready screen
    /// once its "stopped" report (sent right after this broadcast) completes, if the item it has
    /// moved on to is the last one.
    /// </summary>
    private Task HoldReadyScreenBetweenItemsAsync()
    {
        bool movingOn;
        lock (_tracksLock)
        {
            movingOn = _queue.NextAfter(_tracks.ItemId) is not null;
        }

        return movingOn ? HoldReadyScreenAsync() : Task.CompletedTask;
    }

    private Task HandlePlaybackStartAsync(JsonElement? data)
    {
        var info = DeserializeProgress(data);
        if (info is null)
        {
            return Task.CompletedTask;
        }

        OnTracksReported(info, started: true);
        _ = LoadSegmentsAsync(info);

        return _sessionManager.OnPlaybackStart(new PlaybackStartInfo
        {
            ItemId = info.ItemId,
            SessionId = _session.Id,
            MediaSourceId = info.MediaSourceId,
            PlaySessionId = info.PlaySessionId,
            PositionTicks = info.PositionTicks,
            CanSeek = true,
            PlayMethod = info.PlayMethod
        });
    }

    private Task HandlePlaybackProgressAsync(JsonElement? data)
    {
        var info = DeserializeProgress(data);
        if (info is null)
        {
            return Task.CompletedTask;
        }

        OnTracksReported(info, started: false);
        info.SessionId = _session.Id;
        _ = SkipSegmentAsync(info);
        return _sessionManager.OnPlaybackProgress(info);
    }

    /// <summary>Gets the intro and credits of the item that started playing.</summary>
    private async Task LoadSegmentsAsync(PlaybackProgressInfo info)
    {
        try
        {
            if (!_segmentSkip.Start(info.ItemId) || Plugin.Instance?.Configuration is not ({ SkipIntros: true } or { SkipCredits: true }))
            {
                return;
            }

            // Another version of an item has its own times, stored under that version's id.
            var item = (Guid.TryParse(info.MediaSourceId, out var version) ? _libraryManager.GetItemById(version) : null)
                ?? _libraryManager.GetItemById(info.ItemId);
            if (item is null)
            {
                return;
            }

            var segments = await _segmentManager
                .GetSegmentsAsync(item, [MediaSegmentType.Intro, MediaSegmentType.Outro], _libraryManager.GetLibraryOptions(item))
                .ConfigureAwait(false);
            _segmentSkip.Load(info.ItemId, item.RunTimeTicks ?? 0, segments);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not get the intro and credits of item {ItemId}", info.ItemId);
        }
    }

    /// <summary>Skips the intro or the credits if playback just got to them (see <see cref="SegmentSkip"/>).</summary>
    private async Task SkipSegmentAsync(PlaybackProgressInfo info)
    {
        try
        {
            if (Plugin.Instance?.Configuration is not { } config || info.IsPaused || _streamReload is not null || info.PositionTicks is not { } position)
            {
                return;
            }

            bool hasNext;
            lock (_tracksLock)
            {
                hasNext = _queue.NextAfter(info.ItemId) is not null;
            }

            if (_segmentSkip.Check(info.ItemId, position, config.SkipIntros, config.SkipCredits, hasNext) is not { } skip)
            {
                return;
            }

            _logger.LogInformation(
                "Skipping the {Part} of {ItemName} on {Name}",
                skip.IsCredits ? "credits" : "intro",
                _libraryManager.GetItemById(info.ItemId)?.Name,
                _receiver.Name);
            if (skip.SeekToTicks is { } target)
            {
                await SendReceiverCommandAsync("Seek", new SeekOptions { Position = target / 10_000_000d }).ConfigureAwait(false);
                return;
            }

            _skippedCredits = new SkippedCredits(info.ItemId, _mintedTokenUserId);
            await PrepareNextTrackAsync().ConfigureAwait(false);
            await SendReceiverCommandAsync("NextTrack", null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error skipping part of item {ItemId} on Chromecast {Name}", info.ItemId, _receiver.Name);
        }
    }

    private sealed record SkippedCredits(Guid ItemId, Guid UserId);

    /// <summary>
    /// Marks an item whose credits were skipped as watched, once the server has saved the position
    /// the receiver reported for its stop.
    /// </summary>
    private void OnPlaybackStoppedOnServer(object? sender, PlaybackStopEventArgs e)
    {
        if (_skippedCredits is not { } skipped
            || e.Item?.Id != skipped.ItemId
            || e.Users?.FirstOrDefault(u => u.Id == skipped.UserId) is not { } user)
        {
            return;
        }

        _skippedCredits = null;
        try
        {
            if (_userDataManager.GetUserData(user, e.Item) is { } data && (!data.Played || data.PlaybackPositionTicks > 0))
            {
                data.Played = true;
                data.PlaybackPositionTicks = 0;
                _userDataManager.SaveUserData(user, e.Item, data, UserDataSaveReason.PlaybackFinished, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not mark {ItemName} as watched after skipping its credits", e.Item.Name);
        }
    }

    private Task HandlePlaybackStopAsync(JsonElement? data)
    {
        var info = DeserializeProgress(data);
        if (info is null)
        {
            return Task.CompletedTask;
        }

        // When an item plays to its end the receiver broadcasts playbackstop with ItemId blanked.
        // Jellyfin's OnPlaybackStopped finds no item for an empty id and returns before clearing
        // NowPlayingItem, leaving the session "playing" a finished item for good. Fall back to
        // the item that was playing. (From the saffsd fork, 17fb3fd.)
        if (info.ItemId == Guid.Empty)
        {
            var fallback = ResolveStoppedItemId(info.ItemId, _reportedItemId, _session.NowPlayingItem?.Id ?? Guid.Empty);
            if (fallback == Guid.Empty)
            {
                return Task.CompletedTask;
            }

            info.ItemId = fallback;
            info.MediaSourceId ??= fallback.ToString("N", CultureInfo.InvariantCulture);
        }

        return _sessionManager.OnPlaybackStopped(new PlaybackStopInfo
        {
            ItemId = info.ItemId,
            SessionId = _session.Id,
            MediaSourceId = info.MediaSourceId,
            PlaySessionId = info.PlaySessionId,
            PositionTicks = info.PositionTicks
        });
    }

    /// <summary>
    /// Follows which audio/subtitle tracks the receiver uses, and when it moves on to another
    /// item by itself (end of an episode, NextTrack/PreviousTrack) - not because of a PlayNow -
    /// selects the tracks matching the previous item's. The receiver starts queued items with no
    /// track choice, so without this the server's default (e.g. a forced subtitle track listed
    /// first) replaced the track the user had picked, on every next episode.
    /// </summary>
    /// <param name="info">The receiver's report.</param>
    /// <param name="started">Whether this is the item's playbackstart report.</param>
    private void OnTracksReported(PlaybackProgressInfo info, bool started)
    {
        if (info.ItemId == Guid.Empty)
        {
            return;
        }

        TrackState? carry = null;
        Guid? upNext = null;
        (TrackState Tracks, Guid Next)? changed = null;
        var movedOn = false;
        var current = new TrackState(info.ItemId, info.MediaSourceId, info.AudioStreamIndex, info.SubtitleStreamIndex);
        lock (_tracksLock)
        {
            if (info.ItemId != _tracks.ItemId)
            {
                upNext = _queue.NextAfter(info.ItemId);

                if (info.ItemId == _explicitStartItemId)
                {
                    _explicitStartItemId = Guid.Empty;
                    _carryFrom = null;
                }
                else if (_tracks.ItemId != Guid.Empty)
                {
                    _carryFrom = _tracks;
                    movedOn = true;
                }

                _tracks = current;
            }
            else
            {
                // When an item ends the receiver clears its track state and still sends a last
                // report for it without indices; that must not erase the user's choice.
                var before = _tracks;
                _tracks = _tracks with
                {
                    MediaSourceId = info.MediaSourceId ?? _tracks.MediaSourceId,
                    Audio = info.AudioStreamIndex ?? _tracks.Audio,
                    Subtitle = info.SubtitleStreamIndex ?? _tracks.Subtitle
                };

                if (_tracks != before && _queue.NextAfter(info.ItemId) is { } following)
                {
                    changed = (_tracks, following);
                }
            }

            if (started)
            {
                _startedItemId = info.ItemId;
            }

            // Wait until the item plays: the receiver reports the new item as soon as it has its
            // PlaybackInfo, but its subtitle tracks only exist once the player has loaded it, and
            // a subtitle switch before that is accepted (and reported back) but shows nothing.
            // Also wait for a report that says which tracks the receiver actually picked.
            if (_carryFrom is { } from && info.AudioStreamIndex is not null && _startedItemId == info.ItemId)
            {
                carry = from;
                _carryFrom = null;
            }
        }

        if (carry is { } previous)
        {
            _ = CarryTracksOverAsync(previous, current);
        }

        if (changed is { } change)
        {
            RememberTracksForNextItem(change.Tracks, change.Next);
        }

        if (movedOn)
        {
            _subtitlePrefetcher.Prefetch(info.ItemId, urgent: true);
        }

        if (upNext is { } next)
        {
            _ = PrefetchNextItemSubtitlesAsync(info.ItemId, next);
        }
    }

    /// <summary>
    /// Prepares the next item while the current one plays - after a while, so the work (a full
    /// read of the next file for its subtitles) doesn't slow down the current item's start.
    /// </summary>
    private async Task PrefetchNextItemSubtitlesAsync(Guid current, Guid next)
    {
        await Task.Delay(NextItemPrefetchDelay).ConfigureAwait(false);
        TrackState tracks;
        lock (_tracksLock)
        {
            if (_tracks.ItemId != current)
            {
                return;
            }

            tracks = _tracks;
        }

        RememberTracksForNextItem(tracks, next);
        _subtitlePrefetcher.Prefetch(next);
    }

    /// <summary>
    /// Stores the tracks matching the current item's as the next item's remembered selection
    /// (the same per-item user data Jellyfin saves while an item plays). The server uses that as
    /// the default when the receiver moves on, so the next item loads with the right subtitle and
    /// audio track: no flash of the default track, and no stream reload for a subtitle the server
    /// would otherwise not have picked (<see cref="CarryTracksOverAsync"/> stays as the fallback).
    /// Only applies when the user has "remember selections" on (the default).
    /// </summary>
    private void RememberTracksForNextItem(TrackState current, Guid nextItemId)
    {
        try
        {
            var user = _mintedTokenUserId == Guid.Empty ? null : _userManager.GetUserById(_mintedTokenUserId);
            var item = _libraryManager.GetItemById(nextItemId);
            if (user is null || item is null || !item.EnableRememberingTrackSelections)
            {
                return;
            }

            var currentStreams = GetMediaStreams(current.ItemId, current.MediaSourceId);
            var nextStreams = GetMediaStreams(nextItemId, null);
            if (currentStreams.Count == 0 || nextStreams.Count == 0)
            {
                return;
            }

            var subtitle = user.RememberSubtitleSelections ? TrackCarryOver.PickSubtitle(current.Subtitle, currentStreams, nextStreams) : null;
            var audio = user.RememberAudioSelections ? TrackCarryOver.PickAudio(current.Audio, currentStreams, nextStreams) : null;
            var data = _userDataManager.GetUserData(user, item);
            if (data is null
                || ((subtitle is null || subtitle == data.SubtitleStreamIndex) && (audio is null || audio == data.AudioStreamIndex)))
            {
                return;
            }

            data.SubtitleStreamIndex = subtitle ?? data.SubtitleStreamIndex;
            data.AudioStreamIndex = audio ?? data.AudioStreamIndex;
            _userDataManager.SaveUserData(user, item, data, UserDataSaveReason.UpdateUserData, CancellationToken.None);
            _logger.LogInformation("Set the tracks for {ItemName}, next on {Name}: subtitle {Subtitle}, audio {Audio}", item.Name, _receiver.Name, data.SubtitleStreamIndex, data.AudioStreamIndex);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not set the tracks for the next item on Chromecast {Name}", _receiver.Name);
        }
    }

    private async Task CarryTracksOverAsync(TrackState previous, TrackState next)
    {
        try
        {
            var previousStreams = GetMediaStreams(previous.ItemId, previous.MediaSourceId);
            var nextStreams = GetMediaStreams(next.ItemId, next.MediaSourceId);
            if (previousStreams.Count == 0 || nextStreams.Count == 0)
            {
                return;
            }

            var subtitle = TrackCarryOver.PickSubtitle(previous.Subtitle, previousStreams, nextStreams);
            var audio = TrackCarryOver.PickAudio(previous.Audio, previousStreams, nextStreams);

            // Subtitle first: an audio change reloads the stream and takes the receiver's current
            // subtitle choice along, so the reverse order could reload with the old subtitle.
            var changed = false;
            if (subtitle is { } subtitleIndex && subtitleIndex != (next.Subtitle ?? -1))
            {
                _logger.LogInformation("Keeping the subtitle track from the previous item on {Name} (track {Index})", _receiver.Name, subtitleIndex);
                await SendReceiverCommandAsync("SetSubtitleStreamIndex", new SetIndexOptions { Index = subtitleIndex }).ConfigureAwait(false);
                changed = true;
            }

            // When the server picked no subtitle for the new item (no remembered or default
            // track), the receiver loaded it without any subtitle tracks (createStreamInfo skips
            // them all when DefaultSubtitleStreamIndex is null). The switch above then only sets
            // its state - and reports the track as active - while nothing is shown. Reloading the
            // stream (an audio "change" to the same track) requests PlaybackInfo with that
            // subtitle, which loads the tracks with it active.
            var needsReload = changed && subtitle >= 0 && next.Subtitle is null;
            var audioIndex = audio ?? next.Audio;
            if (audioIndex is not null && (audioIndex != next.Audio || needsReload))
            {
                if (changed)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
                }

                if (audioIndex != next.Audio)
                {
                    _logger.LogInformation("Keeping the audio track from the previous item on {Name} (track {Index})", _receiver.Name, audioIndex);
                }
                else
                {
                    _logger.LogInformation("Reloading the stream on {Name} so it loads the subtitle tracks", _receiver.Name);
                }

                await ChangeTrackAsync("SetAudioStreamIndex", audioIndex.Value).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not keep the previous item's tracks on Chromecast {Name}", _receiver.Name);
        }
    }

    private IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId, string? mediaSourceId)
    {
        var sources = _libraryManager.GetItemById(itemId)?.GetMediaSources(false);
        if (sources is null || sources.Count == 0)
        {
            return [];
        }

        var source = sources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase)) ?? sources[0];
        return source.MediaStreams ?? [];
    }

    private PlaybackProgressInfo? DeserializeProgress(JsonElement? data)
    {
        if (data is null || data.Value.ValueKind != JsonValueKind.Object || !data.Value.TryGetProperty("PlayState", out var playState))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PlaybackProgressInfo>(playState.GetRawText(), ApiJsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(ex, "Could not parse playback status from Chromecast receiver: {Data}", playState.GetRawText());
            return null;
        }
    }

    /// <summary>
    /// Works out which item a receiver status refers to when the receiver left <c>ItemId</c> blank.
    /// The receiver blanks it in the <c>playbackstop</c> broadcast it sends as a clip reaches its
    /// end; without a fallback that stop is dropped and the session keeps reporting a finished item
    /// as playing. Prefers the item the receiver was last seen playing, then the item the server
    /// believes is on screen, then nothing (in which case the stop must be left alone).
    /// </summary>
    /// <param name="reported">The item id from the broadcast itself (empty when blanked).</param>
    /// <param name="lastSeenPlaying">The last non-empty item id the receiver reported.</param>
    /// <param name="sessionNowPlaying">The item the session currently reports as playing.</param>
    /// <returns>The item the stop refers to, or <see cref="Guid.Empty"/> if it cannot be determined.</returns>
    internal static Guid ResolveStoppedItemId(Guid reported, Guid lastSeenPlaying, Guid sessionNowPlaying)
    {
        if (reported != Guid.Empty)
        {
            return reported;
        }

        return lastSeenPlaying != Guid.Empty ? lastSeenPlaying : sessionNowPlaying;
    }

    /// <summary>
    /// Whether a <c>playbackstop</c> broadcast means the item on screen has finished - as opposed
    /// to being the previous item's stop arriving after the next one has already started, which is
    /// what the receiver reports during a switch. Clearing the "has an item" flag for a late stop
    /// marked a playing session idle, and the keep-alive then dropped the TV back to its ready
    /// screen mid-cast.
    /// </summary>
    /// <param name="stopped">The item the stop named (empty when the receiver blanked it).</param>
    /// <param name="current">The last item the receiver reported actually playing.</param>
    /// <returns>True if the stop is about the item on screen.</returns>
    internal static bool StopsTheItemOnScreen(Guid stopped, Guid current)
    {
        // A blank id is the receiver's own end-of-media stop, which does mean nothing is left.
        if (stopped == Guid.Empty)
        {
            return true;
        }

        // Nothing known to be playing, so this stop cannot be contradicting a live item.
        if (current == Guid.Empty)
        {
            return true;
        }

        return stopped == current;
    }

    private void OnClientDisconnected(object? sender, EventArgs e)
    {
        _logger.LogInformation("Chromecast {Name} disconnected", _receiver.Name);

        var client = _client;
        var receiverWasOpen = _appTransportId is not null;
        InvalidateConnection();

        if (client is not null)
        {
            client.Disconnected -= OnClientDisconnected;
        }

        // The device drops the connection when the receiver app stops (CLOSE from its transport).
        if (receiverWasOpen && !_closingReceiver && !_disposed)
        {
            _ = Task.Run(() => OnReceiverClosedOnDeviceAsync(null));
            return;
        }

        _ = RevokeAccessTokenAsync();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sessionManager.PlaybackStopped -= OnPlaybackStoppedOnServer;
        StopAppKeepAlive();

        await RevokeAccessTokenAsync().ConfigureAwait(false);

        var client = _client;
        _client = null;

        if (client is not null)
        {
            client.Disconnected -= OnClientDisconnected;

            try
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Error disconnecting Chromecast {Name} during dispose", _receiver.Name);
            }
        }

        lock (_prefetchLock)
        {
            _browsePrefetchCts.Cancel();
        }

        _connectLock.Dispose();
        _launchLock.Dispose();
    }
}

/// <summary>
/// <c>System.Text.Json</c>'s built-in <see cref="Guid"/> converter only accepts the canonical
/// dashed format - Jellyfin's own dashless "N" format (as used internally, including by the cast
/// receiver's own status reporting) fails to parse with it. <c>Guid.Parse(string)</c>
/// itself already handles both (and more), so this just delegates to that instead.
/// </summary>
internal sealed class FlexibleGuidConverter : JsonConverter<Guid>
{
    public override Guid Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return string.IsNullOrEmpty(value) ? Guid.Empty : Guid.Parse(value);
    }

    public override void Write(Utf8JsonWriter writer, Guid value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString());
    }
}

/// <summary>A track change that makes the receiver reload the stream.</summary>
internal sealed record StreamReload(string Command, int Index, int RetriesLeft);

/// <summary>The audio/subtitle tracks the receiver reported for an item.</summary>
internal readonly record struct TrackState(Guid ItemId, string? MediaSourceId, int? Audio, int? Subtitle);

/// <summary>
/// Reads a JSON number into <see cref="long"/> (or null), rounding rather than failing when the
/// value is fractional. The cast receiver's own clock arithmetic produces values like
/// <c>116658329.99999999</c>; <c>System.Text.Json</c>'s built-in <c>long</c> converter rejects
/// those outright, which fails the whole containing payload - so one fractional tick count would
/// silently discard an entire status message (a <c>playbackstop</c> among them).
/// </summary>
internal sealed class LenientInt64Converter : JsonConverter<long>
{
    public override long Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        if (reader.TryGetInt64(out var exact))
        {
            return exact;
        }

        return reader.TryGetDouble(out var approximate) ? (long)Math.Round(approximate) : 0;
    }

    public override void Write(Utf8JsonWriter writer, long value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}

/// <summary>
/// The <see cref="int"/> counterpart of <see cref="LenientInt64Converter"/>; see that type for why.
/// </summary>
internal sealed class LenientInt32Converter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return 0;
        }

        if (reader.TryGetInt32(out var exact))
        {
            return exact;
        }

        return reader.TryGetDouble(out var approximate) ? (int)Math.Round(approximate) : 0;
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
        => writer.WriteNumberValue(value);
}
