using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Chromecast.Configuration;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaSegments;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;
using Sharpcaster;
using Sharpcaster.Models;

namespace Jellyfin.Plugin.Chromecast.Discovery;

/// <summary>
/// Discovers Chromecast devices on the local network via mDNS and exposes each one as a
/// controllable Jellyfin <see cref="SessionInfo"/>, mirroring how the built-in DLNA PlayTo
/// feature turns discovered renderers into cast targets. This is what makes Chromecast devices
/// show up in the same "Play On" cast interface on every Jellyfin client - including
/// iOS/iPadOS/macOS, which cannot use Google's Chrome/Android-only Cast Sender SDK at all.
/// </summary>
public sealed class ChromecastDiscoveryManager : IDisposable
{
    private readonly ILogger<ChromecastDiscoveryManager> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ISessionManager _sessionManager;
    private readonly ILibraryManager _libraryManager;
    private readonly IUserManager _userManager;
    private readonly IDtoService _dtoService;
    private readonly IServerApplicationHost _appHost;
    private readonly IUserDataManager _userDataManager;
    private readonly SubtitlePrefetcher _subtitlePrefetcher;
    private readonly IMediaSegmentManager _segmentManager;
    private readonly ManualDevices _manualDevices;
    private readonly ChromecastLocator _locator;
    private readonly ConcurrentDictionary<string, DateTime> _lastSeen = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _missedScans = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ChromecastReceiver> _receivers = new(StringComparer.OrdinalIgnoreCase);

    // When the mDNS search last found each device, and the settings address each other one came from.
    private readonly ConcurrentDictionary<string, DateTime> _foundBySearch = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _addedByAddress = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _addDeviceLock = new(1, 1);
    private readonly Timer _staleSweepTimer;
    private static readonly TimeSpan ScanTime = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _loopCts = new();
    private IReadOnlyList<string> _appliedAddresses;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChromecastDiscoveryManager"/> class.
    /// </summary>
    public ChromecastDiscoveryManager(
        ILoggerFactory loggerFactory,
        ISessionManager sessionManager,
        ILibraryManager libraryManager,
        IUserManager userManager,
        IDtoService dtoService,
        IServerApplicationHost appHost,
        IUserDataManager userDataManager,
        SubtitlePrefetcher subtitlePrefetcher,
        IMediaSegmentManager segmentManager,
        ManualDevices manualDevices)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<ChromecastDiscoveryManager>();
        _sessionManager = sessionManager;
        _libraryManager = libraryManager;
        _userManager = userManager;
        _dtoService = dtoService;
        _appHost = appHost;
        _userDataManager = userDataManager;
        _subtitlePrefetcher = subtitlePrefetcher;
        _segmentManager = segmentManager;
        _manualDevices = manualDevices;
        _appliedAddresses = GetManualAddresses();

        // The locator logs several Information lines per scan (every 30 s, forever) - only show
        // them when the plugin's "Verbose logging" setting is on.
        _locator = new ChromecastLocator(new VerboseGatedLogger<ChromecastLocator>(loggerFactory.CreateLogger<ChromecastLocator>(), routineInfoIsVerbose: true));

        var staleCheckInterval = TimeSpan.FromSeconds(Math.Max(15, GetConfig().DeviceStaleAfterSeconds / 2));
        _staleSweepTimer = new Timer(SweepStaleDevices, null, staleCheckInterval, staleCheckInterval);
    }

    /// <summary>
    /// Starts polling the local network for Chromecast devices.
    /// </summary>
    public void Start()
    {
        var interval = TimeSpan.FromSeconds(Math.Max(5, GetConfig().DiscoveryIntervalSeconds));
        _logger.LogInformation("Starting Chromecast mDNS discovery (interval: {Interval})", interval);

        // ChromecastLocator's FindReceiversAsync() is called on every cycle (rather than relying
        // on a "device found" event that only fires once per device for the locator's lifetime)
        // so that liveness is refreshed for devices we already know about too, not just newly
        // seen ones.
        if (Plugin.Instance is not null)
        {
            Plugin.Instance.ConfigurationChanged += OnConfigurationChanged;
        }

        _sessionManager.SessionEnded += OnSessionEnded;
        _ = Task.Run(() => RunDiscoveryLoopAsync(interval, _loopCts.Token));
    }

    /// <summary>
    /// A controller ends its own session to disconnect the Jellyfin apps connected to it (they
    /// only let go of a remote player when it disappears from the session list). Put the
    /// Chromecast back in the cast menu a few seconds later, once that update has gone out,
    /// instead of waiting for the next discovery scan.
    /// </summary>
    private void OnSessionEnded(object? sender, SessionEventArgs e)
    {
        var deviceId = e.SessionInfo.DeviceId;
        if (_disposed
            || !string.Equals(e.SessionInfo.Client, "Chromecast", StringComparison.Ordinal)
            || deviceId is null
            || !_receivers.TryGetValue(deviceId, out var receiver))
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _loopCts.Token).ConfigureAwait(false);
                if (_receivers.ContainsKey(deviceId))
                {
                    await ProcessReceiverAsync(receiver).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not add Chromecast {Name} back to the cast menu", receiver.Name);
            }
        });
    }

    private async Task RunDiscoveryLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var lookup = _manualDevices.LookUpAsync(GetManualAddresses(), cancellationToken);
                foreach (var receiver in await SearchAsync().ConfigureAwait(false))
                {
                    var deviceId = GetStableDeviceId(receiver);
                    seen.Add(deviceId);
                    _foundBySearch[deviceId] = DateTime.UtcNow;
                    await ProcessReceiverAsync(receiver).ConfigureAwait(false);
                }

                await ProcessManualDevicesAsync(await lookup.ConfigureAwait(false), seen).ConfigureAwait(false);
                await CheckUnseenDevicesAsync(seen).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error during Chromecast discovery scan, will retry next cycle");
            }

            try
            {
                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Searches the local network. A failure (another program holding the mDNS port, for example)
    /// must not keep the Chromecasts entered by address from being checked.
    /// </summary>
    private async Task<IEnumerable<ChromecastReceiver>> SearchAsync()
    {
        try
        {
            // By default the locator listens for 400 ms and stops as soon as *any* device has
            // answered, so with several Chromecasts a slower one is regularly missed - often
            // enough in a row to be dropped from the cast menu. One full-length listen instead.
            return await _locator.FindReceiversAsync(ScanTime, ScanTime, ScanTime).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Error during Chromecast discovery scan, will retry next cycle");
            return [];
        }
    }

    private static IReadOnlyList<string> GetManualAddresses() => ManualDevices.Clean(GetConfig().ManualAddresses);

    /// <summary>
    /// Adds the Chromecasts found at the addresses in the settings, and removes the ones whose
    /// address was taken out or now belongs to another device.
    /// </summary>
    /// <param name="devices">The results of looking up the addresses.</param>
    /// <param name="seen">The devices the search just found; the ones added here are added to it.</param>
    private async Task ProcessManualDevicesAsync(IReadOnlyList<ManualDevice> devices, HashSet<string> seen)
    {
        // The settings can have changed during the lookup.
        var addresses = GetManualAddresses();
        foreach (var device in devices)
        {
            if (device.Receiver is null || !addresses.Contains(device.Address, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var deviceId = GetStableDeviceId(device.Receiver);
            _addedByAddress[deviceId] = device.Address;
            foreach (var previous in _addedByAddress.Where(a => a.Value == device.Address && a.Key != deviceId))
            {
                await ForgetManualDeviceAsync(previous.Key).ConfigureAwait(false);
            }

            if (seen.Add(deviceId))
            {
                await ProcessReceiverAsync(device.Receiver).ConfigureAwait(false);
            }
        }

        foreach (var removed in _addedByAddress.Where(a => !addresses.Contains(a.Value, StringComparer.OrdinalIgnoreCase)))
        {
            await ForgetManualDeviceAsync(removed.Key).ConfigureAwait(false);
        }
    }

    private async Task ForgetManualDeviceAsync(string deviceId)
    {
        _addedByAddress.TryRemove(deviceId, out _);

        // The search finds it as well (it misses a device now and then, hence the margin).
        if (_foundBySearch.TryGetValue(deviceId, out var found) && DateTime.UtcNow - found < TimeSpan.FromMinutes(5))
        {
            return;
        }

        await _addDeviceLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // First, so that it isn't put back when its session ends (OnSessionEnded).
            _receivers.TryRemove(deviceId, out _);
            foreach (var session in _sessionManager.Sessions.ToList())
            {
                var entry = session.SessionControllers.OfType<CastAsUserController>().FirstOrDefault();
                if (entry is not null && string.Equals(entry.ChromecastDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    await EndCastAsEntryAsync(_sessionManager, entry).ConfigureAwait(false);
                }
                else if (session.SessionControllers.OfType<ChromecastSessionController>().Any() && string.Equals(session.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogInformation("Removed Chromecast {Name}: its address is no longer in the settings", session.DeviceName);
                    await _sessionManager.ReportSessionEnded(session.Id).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _addDeviceLock.Release();
        }
    }

    /// <summary>
    /// The name a Chromecast is shown under in Jellyfin: the admin's custom name if one is set in
    /// the plugin settings, otherwise the optional prefix plus the Chromecast's own name.
    /// </summary>
    private static string GetDisplayName(string receiverName, string deviceId)
    {
        var config = GetConfig();
        var custom = (config.DeviceSettings ?? [])
            .FirstOrDefault(d => string.Equals(d.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))?.Name;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            return custom.Trim();
        }

        return string.IsNullOrEmpty(config.DeviceNamePrefix) ? receiverName : config.DeviceNamePrefix + receiverName;
    }

    /// <summary>
    /// Applies renamed Chromecasts right after the settings are saved, instead of on the next scan.
    /// </summary>
    private void OnConfigurationChanged(object? sender, MediaBrowser.Model.Plugins.BasePluginConfiguration e)
    {
        foreach (var session in _sessionManager.Sessions)
        {
            var controller = session.SessionControllers.OfType<ChromecastSessionController>().FirstOrDefault();
            if (controller is not null)
            {
                session.DeviceName = GetDisplayName(controller.ReceiverName, session.DeviceId);
            }
        }

        // Don't wait for the next scan when an address was added or taken out.
        var addresses = GetManualAddresses();
        if (!addresses.SequenceEqual(_appliedAddresses, StringComparer.OrdinalIgnoreCase))
        {
            _appliedAddresses = addresses;
            _ = Task.Run(async () =>
            {
                try
                {
                    var devices = await _manualDevices.LookUpAsync(addresses, _loopCts.Token).ConfigureAwait(false);
                    await ProcessManualDevicesAsync(devices, _foundBySearch.Where(f => DateTime.UtcNow - f.Value < TimeSpan.FromMinutes(2)).Select(f => f.Key).ToHashSet(StringComparer.OrdinalIgnoreCase)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error looking up the Chromecasts entered by address");
                }
            });
        }

        _ = Task.Run(async () =>
        {
            foreach (var receiver in _receivers.Values)
            {
                await _addDeviceLock.WaitAsync().ConfigureAwait(false);
                try
                {
                    var deviceId = GetStableDeviceId(receiver);
                    await SyncCastAsEntriesAsync(deviceId, GetDisplayName(receiver.Name, deviceId), receiver.DeviceUri.Host).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error updating the users to cast as on {Name}", receiver.Name);
                }
                finally
                {
                    _addDeviceLock.Release();
                }
            }
        });
    }

    /// <summary>
    /// Adds, renames and removes a Chromecast's extra cast menu entries, one per user chosen under
    /// "Cast as another user" (see <see cref="CastAsUserController"/>).
    /// </summary>
    private async Task SyncCastAsEntriesAsync(string deviceId, string displayName, string host)
    {
        var users = (GetConfig().CastAsUserIds ?? [])
            .Distinct()
            .Select(id => id == Guid.Empty ? null : _userManager.GetUserById(id))
            .Where(u => u is not null && !u.HasPermission(PermissionKind.IsDisabled))
            .ToDictionary(u => u!.Id, u => u!);

        foreach (var session in _sessionManager.Sessions.ToList())
        {
            var entry = session.SessionControllers.OfType<CastAsUserController>().FirstOrDefault();
            if (entry is null || !string.Equals(entry.ChromecastDeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (users.Remove(entry.UserId, out var user))
            {
                session.UserName = user.Username;
                session.DeviceName = $"{displayName} ({user.Username})";
            }
            else
            {
                await EndCastAsEntryAsync(_sessionManager, entry).ConfigureAwait(false);
            }
        }

        foreach (var user in users.Values)
        {
            // Created without a user, who is filled in right after: creating it as the user would
            // mark them as just active and log "is online" in the dashboard at every server start.
            // The server files a session under the user it was created with, hence EndCastAsEntryAsync.
            var session = await _sessionManager
                .LogSessionActivity("Chromecast", _appHost.ApplicationVersionString, $"{deviceId}-as-{user.Id:N}", $"{displayName} ({user.Username})", host, null)
                .ConfigureAwait(false);
            session.UserId = user.Id;
            session.UserName = user.Username;

            // Only now does it have a controller, so it was never usable without its owner.
            session.AddController(new CastAsUserController(session, deviceId, user.Id, _sessionManager));
            _sessionManager.ReportCapabilities(session.Id, session.Id, CreateCapabilities());
            _logger.LogInformation("Added {Name} to the cast menu for casting as {User}", session.DeviceName, user.Username);
        }
    }

    /// <summary>Removes an entry, filed by the server under the empty user it was created with.</summary>
    internal static async Task EndCastAsEntryAsync(ISessionManager sessionManager, CastAsUserController entry)
    {
        CastAsUserController.Mirror(null, entry.Session);
        entry.Session.SessionControllers = [];
        entry.Session.UserId = Guid.Empty;
        entry.Session.UserName = null;
        await sessionManager.ReportSessionEnded(entry.Session.Id).ConfigureAwait(false);
    }

    /// <summary>
    /// mDNS answers get lost routinely, so a device missing from one scan proves nothing. Ask it
    /// directly instead: if its cast port answers it is still there; if it is silent on two scans
    /// in a row (about a minute) it is unplugged or off, and leaves the cast menu.
    /// </summary>
    private async Task CheckUnseenDevicesAsync(HashSet<string> seen)
    {
        foreach (var session in _sessionManager.Sessions.ToList())
        {
            var controller = session.SessionControllers.OfType<ChromecastSessionController>().FirstOrDefault();
            if (controller is null)
            {
                continue;
            }

            if (seen.Contains(session.DeviceId))
            {
                _missedScans[session.DeviceId] = 0;
                continue;
            }

            if (!controller.IsOnline)
            {
                continue;
            }

            if (await controller.ProbeAsync().ConfigureAwait(false))
            {
                _missedScans[session.DeviceId] = 0;
                _lastSeen[session.DeviceId] = DateTime.UtcNow;
                continue;
            }

            var missed = _missedScans.AddOrUpdate(session.DeviceId, 1, (_, count) => count + 1);
            if (missed >= 2)
            {
                _logger.LogInformation("Chromecast {Name} is not answering, removing it from the cast menu until it is back", session.DeviceName);
                controller.OnUnreachable();
            }
        }
    }

    private static PluginConfiguration GetConfig() => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    private async Task ProcessReceiverAsync(ChromecastReceiver receiver)
    {
        if (_disposed)
        {
            return;
        }

        var deviceId = GetStableDeviceId(receiver);
        _receivers[deviceId] = receiver;
        _lastSeen[deviceId] = DateTime.UtcNow;

        await _addDeviceLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            var existing = _sessionManager.Sessions.FirstOrDefault(s => string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
            var controller = existing?.SessionControllers.OfType<ChromecastSessionController>().FirstOrDefault();
            if (controller is not null)
            {
                // Already tracked - just refresh the receiver info in case the IP changed, and
                // clear any stale flag now that it has responded again.
                controller.UpdateReceiver(receiver, GetServerAddress(receiver));
                existing!.DeviceName = GetDisplayName(receiver.Name, deviceId);
            }
            else
            {
                await AddDeviceAsync(receiver, deviceId).ConfigureAwait(false);
            }

            await SyncCastAsEntriesAsync(deviceId, GetDisplayName(receiver.Name, deviceId), receiver.DeviceUri.Host).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error registering Chromecast device {Name}", receiver.Name);
        }
        finally
        {
            _addDeviceLock.Release();
        }
    }

    private async Task AddDeviceAsync(ChromecastReceiver receiver, string deviceId)
    {
        var deviceName = GetDisplayName(receiver.Name, deviceId);

        var sessionInfo = await _sessionManager
            .LogSessionActivity("Chromecast", _appHost.ApplicationVersionString, deviceId, deviceName, receiver.DeviceUri.Host, null)
            .ConfigureAwait(false);

        var serverAddress = GetServerAddress(receiver);

        var controller = new ChromecastSessionController(
            sessionInfo,
            receiver,
            serverAddress,
            _sessionManager,
            _libraryManager,
            _userManager,
            _dtoService,
            _appHost,
            _userDataManager,
            _subtitlePrefetcher,
            _segmentManager,
            _loggerFactory);

        sessionInfo.AddController(controller);

        _sessionManager.ReportCapabilities(sessionInfo.Id, sessionInfo.Id, CreateCapabilities());

        _logger.LogInformation("Chromecast session created for {Name} ({Model}) at {Uri}", receiver.Name, receiver.Model, receiver.DeviceUri);
    }

    private static ClientCapabilities CreateCapabilities()
        => new()
        {
            PlayableMediaTypes = new[] { MediaType.Video, MediaType.Audio },
            // Clients only show track pickers for commands listed here: jellyfin-web's item
            // details page hides its whole version/audio/subtitle block unless the active
            // player advertises PlayMediaSource, and its remote-control UI checks
            // SetAudioStreamIndex/SetSubtitleStreamIndex before offering track switching.
            // DisplayContent enables the clients' "display mirroring" (on by default), which is the
            // only signal the server gets before Play that someone is casting here. EndSession is
            // deliberately absent: jellyfin-web's session player has no endSession(), so
            // advertising it would break the Disconnect button.
            SupportedCommands = new[]
            {
                GeneralCommandType.DisplayContent,
                GeneralCommandType.PlayMediaSource,
                GeneralCommandType.SetAudioStreamIndex,
                GeneralCommandType.SetSubtitleStreamIndex,
                GeneralCommandType.VolumeUp,
                GeneralCommandType.VolumeDown,
                GeneralCommandType.Mute,
                GeneralCommandType.Unmute,
                GeneralCommandType.ToggleMute,
                GeneralCommandType.SetVolume
            },
            SupportsMediaControl = true
        };

    private string GetServerAddress(ChromecastReceiver receiver)
    {
        try
        {
            var ip = IPAddress.Parse(receiver.DeviceUri.Host);
            return _appHost.GetSmartApiUrl(ip);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve a smart API URL for {Host}, falling back to local access URL", receiver.DeviceUri.Host);
            return _appHost.GetApiUrlForLocalAccess();
        }
    }

    private static string GetStableDeviceId(ChromecastReceiver receiver)
    {
        if (receiver.ExtraInformation is not null && receiver.ExtraInformation.TryGetValue("id", out var id) && !string.IsNullOrWhiteSpace(id))
        {
            return "chromecast-" + id;
        }

        // Fall back to a hash of the name + host, which is stable as long as the device isn't renamed.
        using var md5 = MD5.Create();
        var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(receiver.Name + "|" + receiver.DeviceUri.Host));
        return "chromecast-" + Convert.ToHexString(bytes);
    }

    private async void SweepStaleDevices(object? state)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var maxAge = TimeSpan.FromSeconds(Math.Max(30, GetConfig().DeviceStaleAfterSeconds));
            var now = DateTime.UtcNow;

            foreach (var session in _sessionManager.Sessions)
            {
                var controller = session.SessionControllers.OfType<ChromecastSessionController>().FirstOrDefault();
                if (controller is null)
                {
                    continue;
                }

                if (!controller.IsOnline || !_lastSeen.TryGetValue(session.DeviceId, out var lastSeen) || now - lastSeen <= maxAge)
                {
                    continue;
                }

                // Fallback for the per-scan check above: only drop a device that really is gone.
                if (await controller.ProbeAsync().ConfigureAwait(false))
                {
                    _lastSeen[session.DeviceId] = DateTime.UtcNow;
                    continue;
                }

                _logger.LogInformation("Chromecast {Name} has not responded in {Age}, removing it from the cast menu until it is back", session.DeviceName, now - lastSeen);
                controller.OnUnreachable();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while sweeping for stale Chromecast sessions");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (Plugin.Instance is not null)
        {
            Plugin.Instance.ConfigurationChanged -= OnConfigurationChanged;
        }

        _sessionManager.SessionEnded -= OnSessionEnded;

        _loopCts.Cancel();
        _loopCts.Dispose();
        _locator.Dispose();
        _staleSweepTimer.Dispose();
        _addDeviceLock.Dispose();
    }
}
