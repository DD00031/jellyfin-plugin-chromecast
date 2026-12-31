using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Chromecast.Configuration;

/// <summary>
/// Configuration for the Chromecast plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Initializes a new instance of the <see cref="PluginConfiguration"/> class.
    /// </summary>
    public PluginConfiguration()
    {
        DiscoveryIntervalSeconds = 30;
        DeviceStaleAfterSeconds = 120;
        DeviceNamePrefix = string.Empty;
        UseUnstableReceiver = false;
        OpenReceiverOnConnect = true;
        IdleCloseMinutes = 15;
        SkipSpeedTest = false;
        StreamingBitrateMbps = 20;
        LastCastTargets = [];
        DeviceSettings = [];
        ManualAddresses = [];
        ReadyScreenHiddenLibraryIds = [];
        CastAsMenu = false;
        CastAsUserIds = [];
        SkipIntros = false;
        SkipCredits = false;
        SubtitleTimingMenu = false;
        SubtitleTimings = [];
        RemoteScreen = "off";
        EnableDebugLogging = false;
    }

    /// <summary>
    /// Gets or sets how often (in seconds) the plugin scans the local network for Chromecast devices.
    /// </summary>
    public int DiscoveryIntervalSeconds { get; set; }

    /// <summary>
    /// Gets or sets how long (in seconds) a Chromecast device may go unseen before its session is
    /// marked inactive and removed from the "Play On" device list.
    /// </summary>
    public int DeviceStaleAfterSeconds { get; set; }

    /// <summary>
    /// Gets or sets an optional prefix added to the device name shown in the Jellyfin cast menu,
    /// e.g. "Chromecast - " so it is easy to tell apart from other session types.
    /// </summary>
    public string DeviceNamePrefix { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to launch the "unstable" build of Jellyfin's cast
    /// receiver (app ID 6F511C87, built from every upstream commit) instead of the "stable" build
    /// (F007D354, built from release tags). Defaults to false since stable v1.3.2 has the external
    /// subtitle fix that made unstable the default in 0.1.3.0-0.1.7.1 (see CLAUDE.md); a saved
    /// value is kept. Matches the same choice available to Chrome users under Settings &gt;
    /// Playback &gt; Google Cast version.
    /// </summary>
    public bool UseUnstableReceiver { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to open the receiver's "ready" screen as soon as a
    /// Jellyfin client connects to a remote player. Clients don't say which target they picked, so
    /// this opens the Chromecast that user cast to last (or the only one there is); a wrong guess
    /// is closed again as soon as the user sends anything to the Chromecast they actually chose.
    /// </summary>
    public bool OpenReceiverOnConnect { get; set; }

    /// <summary>
    /// Gets or sets how long (in minutes) Jellyfin stays open on a Chromecast with nothing playing
    /// and nothing sent to it. The Chromecast itself closes an idle receiver after about 5 minutes
    /// (CAF's idle timeout, which the receiver only turns off in its debug builds); the plugin
    /// reopens it until this time is up. Then it closes it and disconnects the Jellyfin apps that
    /// were connected to the Chromecast. Minimum 5.
    /// </summary>
    public int IdleCloseMinutes { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the receiver is told what bitrate to use
    /// (<see cref="StreamingBitrateMbps"/>) instead of measuring the connection itself. Its
    /// measurement takes 4 to 8 seconds before the first playback after the receiver opens.
    /// </summary>
    public bool SkipSpeedTest { get; set; }

    /// <summary>
    /// Gets or sets the bitrate, in megabits per second, used when <see cref="SkipSpeedTest"/> is on.
    /// </summary>
    public int StreamingBitrateMbps { get; set; }

    /// <summary>
    /// Gets or sets the Chromecast each user cast to last. Maintained by the plugin, not shown in
    /// the settings page; kept here so the connect guess survives server restarts.
    /// </summary>
    public LastCastTarget[] LastCastTargets { get; set; }

    /// <summary>
    /// Gets or sets per-Chromecast choices made in the settings page (custom name, hidden).
    /// </summary>
    public ChromecastDeviceSettings[] DeviceSettings { get; set; }

    /// <summary>
    /// Gets or sets the addresses (IPv4 or host name) of Chromecasts the search can't find, such as
    /// ones reached over a VPN.
    /// </summary>
    public string[] ManualAddresses { get; set; }

    /// <summary>
    /// Gets or sets the libraries whose pictures stay off the ready screen; empty (the default) to
    /// show all the casting user can see. Hidden rather than shown ones, so a new library is shown.
    /// </summary>
    public System.Guid[] ReadyScreenHiddenLibraryIds { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether administrators get a "Cast as" choice in the web
    /// client's cast menu (see <c>Web/castas.js</c>).
    /// </summary>
    public bool CastAsMenu { get; set; }

    /// <summary>
    /// Gets or sets the users who get their own cast menu entry on every Chromecast, so someone
    /// allowed to control other users' devices can cast as them; empty (the default) for none.
    /// </summary>
    public System.Guid[] CastAsUserIds { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether intros are skipped, at the times in Jellyfin's media
    /// segments (from Intro Skipper, for example; see <c>SegmentSkip</c>).
    /// </summary>
    public bool SkipIntros { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether credits are skipped, usually by going to the next
    /// item in the queue.
    /// </summary>
    public bool SkipCredits { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the subtitle menu of a cast also offers to show
    /// the subtitles earlier or later (see <c>SubtitleTiming</c>).
    /// </summary>
    public bool SubtitleTimingMenu { get; set; }

    /// <summary>
    /// Gets or sets the remote control screen shown while casting: <c>off</c> for Jellyfin's own,
    /// <c>artwork</c> or <c>neutralfin</c> for the plugin's (see <c>Web.RemoteScreen</c>).
    /// </summary>
    public string RemoteScreen { get; set; }

    /// <summary>
    /// Gets or sets the subtitle tracks that were moved. Maintained by the plugin.
    /// </summary>
    public SubtitleTimingEntry[] SubtitleTimings { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether routine discovery output and CastV2 protocol
    /// detail are written to the server log (see <c>VerboseGatedLogger</c>).
    /// </summary>
    public bool EnableDebugLogging { get; set; }
}

/// <summary>
/// The Chromecast a user cast to last.
/// </summary>
public class LastCastTarget
{
    /// <summary>
    /// Gets or sets the user's id.
    /// </summary>
    public System.Guid UserId { get; set; }

    /// <summary>
    /// Gets or sets the Chromecast session's device id.
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;
}

/// <summary>
/// An admin's choices for one Chromecast.
/// </summary>
public class ChromecastDeviceSettings
{
    /// <summary>
    /// Gets or sets the Chromecast session's device id.
    /// </summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the name to show in Jellyfin instead of the Chromecast's own; empty for none.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this Chromecast is left out of the cast menu.
    /// </summary>
    public bool Hidden { get; set; }
}

/// <summary>
/// How far one subtitle track is moved.
/// </summary>
public class SubtitleTimingEntry
{
    /// <summary>
    /// Gets or sets the media source id, without dashes.
    /// </summary>
    public string MediaSourceId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the track's stream index.
    /// </summary>
    public int Index { get; set; }

    /// <summary>
    /// Gets or sets the offset in milliseconds; positive is later.
    /// </summary>
    public int OffsetMs { get; set; }
}
