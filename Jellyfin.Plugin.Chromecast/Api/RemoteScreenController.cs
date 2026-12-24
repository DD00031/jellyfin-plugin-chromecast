using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using Jellyfin.Plugin.Chromecast.Session;
using Jellyfin.Plugin.Chromecast.Web;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Chromecast.Api;

/// <summary>
/// What the plugin's remote control screen needs besides Jellyfin's own API.
/// </summary>
[ApiController]
[Route("Chromecast/Remote")]
public class RemoteScreenController : ControllerBase
{
    private readonly ISessionManager _sessionManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteScreenController"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    public RemoteScreenController(ISessionManager sessionManager)
    {
        _sessionManager = sessionManager;
    }

    /// <summary>
    /// Gets the script. Loaded by the web client's page before anyone has signed in.
    /// </summary>
    /// <returns>The script.</returns>
    [HttpGet("Script.js")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetScript() => Script(RemoteScreen.Script);

    /// <summary>
    /// Gets the script of the "Cast as" choice in the cast menu.
    /// </summary>
    /// <returns>The script.</returns>
    [HttpGet("CastAs.js")]
    [AllowAnonymous]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult GetCastAsScript() => Script(RemoteScreen.CastAsScript);

    private FileContentResult Script(WebScript script)
    {
        Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        return File(script.Content, "text/javascript; charset=utf-8");
    }

    /// <summary>
    /// Gets the play queue of a Chromecast.
    /// </summary>
    /// <param name="sessionId">The id of the cast menu entry's session.</param>
    /// <returns>The ids of the queued items, in order; 404 if the user can't control the session.</returns>
    [HttpGet("Queue/{sessionId}")]
    [Authorize]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<IEnumerable<string>> GetQueue([FromRoute] string sessionId)
    {
        _ = Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var userId);
        var isApiKey = string.Equals(User.FindFirstValue("Jellyfin-IsApiKey"), "true", StringComparison.OrdinalIgnoreCase);
        var session = _sessionManager.GetSessions(userId, null, null, userId, isApiKey).Any(s => s.Id == sessionId)
            ? _sessionManager.Sessions.FirstOrDefault(s => s.Id == sessionId)
            : null;

        var deviceId = session?.SessionControllers.OfType<CastAsUserController>().FirstOrDefault()?.ChromecastDeviceId ?? session?.DeviceId;
        var controller = _sessionManager.Sessions
            .SelectMany(s => s.SessionControllers)
            .OfType<ChromecastSessionController>()
            .FirstOrDefault(c => string.Equals(c.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));

        return controller is null
            ? NotFound()
            : Ok(controller.GetQueue().Select(id => id.ToString("N", CultureInfo.InvariantCulture)));
    }
}
