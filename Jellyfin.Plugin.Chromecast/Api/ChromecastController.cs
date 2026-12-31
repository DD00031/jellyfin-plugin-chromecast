using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Chromecast.Discovery;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Chromecast.Api;

/// <summary>
/// Admin-only endpoints behind the plugin's settings page: which Chromecasts were found, and a
/// way to check that one responds.
/// </summary>
[ApiController]
[Route("Chromecast")]
[Authorize(Policy = Policies.RequiresElevation)]
public class ChromecastController : ControllerBase
{
    private readonly ISessionManager _sessionManager;
    private readonly ManualDevices _manualDevices;

    /// <summary>
    /// Initializes a new instance of the <see cref="ChromecastController"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="manualDevices">Instance of the <see cref="ManualDevices"/> class.</param>
    public ChromecastController(ISessionManager sessionManager, ManualDevices manualDevices)
    {
        _sessionManager = sessionManager;
        _manualDevices = manualDevices;
    }

    /// <summary>
    /// Lists the Chromecasts the plugin has found since the server started.
    /// </summary>
    /// <returns>The discovered Chromecasts.</returns>
    [HttpGet("Devices")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<ChromecastDeviceInfo>>> GetDevices()
    {
        // Ask each device directly, so the list is right at the moment it is opened rather than
        // whenever discovery last got round to noticing a change.
        var devices = await Task.WhenAll(GetControllers().Select(async c =>
        {
            var online = c.IsOnline && await c.ProbeAsync().ConfigureAwait(false);
            return new ChromecastDeviceInfo
            {
                DeviceId = c.DeviceId,
                Name = c.ReceiverName,
                DisplayName = c.DisplayName,
                Model = c.Model,
                Address = c.Host,
                IsOnline = online,
                IsHidden = c.IsHidden,
                IsReceiverOpen = online && c.IsReceiverOpen,
                NowPlaying = online ? c.NowPlaying : null
            };
        })).ConfigureAwait(false);

        return Ok(devices.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Checks the addresses entered in the settings.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>What was found at each address.</returns>
    [HttpGet("Addresses")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task<ActionResult<IEnumerable<ChromecastAddressInfo>>> GetAddresses(CancellationToken cancellationToken)
    {
        var addresses = ManualDevices.Clean(Plugin.Instance?.Configuration.ManualAddresses);
        var devices = await _manualDevices.LookUpAsync(addresses, cancellationToken).ConfigureAwait(false);
        return Ok(devices.Select(d => new ChromecastAddressInfo { Address = d.Address, State = d.State.ToString(), Name = d.Receiver?.Name }));
    }

    /// <summary>
    /// Shows Jellyfin's ready screen on a Chromecast for a few seconds.
    /// </summary>
    /// <param name="deviceId">The Chromecast's device id, from <see cref="GetDevices"/>.</param>
    /// <returns>204 if the Chromecast responded, 404 if it is unknown, 503 if it did not respond.</returns>
    [HttpPost("Devices/{deviceId}/Test")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult> TestDevice([FromRoute] string deviceId)
    {
        var controller = GetControllers().FirstOrDefault(c => string.Equals(c.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (controller is null)
        {
            return NotFound();
        }

        return await controller.TestAsync().ConfigureAwait(false)
            ? NoContent()
            : StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    private IEnumerable<ChromecastSessionController> GetControllers()
        => _sessionManager.Sessions.SelectMany(s => s.SessionControllers).OfType<ChromecastSessionController>();
}

/// <summary>
/// What was found at an address entered in the settings.
/// </summary>
public class ChromecastAddressInfo
{
    /// <summary>Gets or sets the address as entered.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>Gets or sets the result: Found, Unidentified, Unreachable or Invalid.</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the Chromecast, if found.</summary>
    public string? Name { get; set; }
}

/// <summary>
/// A discovered Chromecast, as shown in the settings page.
/// </summary>
public class ChromecastDeviceInfo
{
    /// <summary>Gets or sets the device id of the Chromecast's Jellyfin session.</summary>
    public string DeviceId { get; set; } = string.Empty;

    /// <summary>Gets or sets the name the Chromecast itself reports.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the name shown in Jellyfin's cast menu.</summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>Gets or sets the model name.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Gets or sets the network address.</summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>Gets or sets a value indicating whether it answered a recent discovery scan.</summary>
    public bool IsOnline { get; set; }

    /// <summary>Gets or sets a value indicating whether it is hidden from the cast menu.</summary>
    public bool IsHidden { get; set; }

    /// <summary>Gets or sets a value indicating whether the Jellyfin receiver is open on it.</summary>
    public bool IsReceiverOpen { get; set; }

    /// <summary>Gets or sets the name of what is playing, if anything.</summary>
    public string? NowPlaying { get; set; }
}
