using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.Chromecast.Session;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Chromecast.Api;

/// <summary>
/// Behind the "Cast as" choice in the cast menu (<c>Web/castas.js</c>). For administrators only: it
/// uses another user's account.
/// </summary>
[ApiController]
[Route("Chromecast/CastAs")]
[Authorize(Policy = Policies.RequiresElevation)]
public class CastAsController : ControllerBase
{
    private readonly ISessionManager _sessionManager;
    private readonly IUserManager _userManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="CastAsController"/> class.
    /// </summary>
    /// <param name="sessionManager">Instance of the <see cref="ISessionManager"/> interface.</param>
    /// <param name="userManager">Instance of the <see cref="IUserManager"/> interface.</param>
    public CastAsController(ISessionManager sessionManager, IUserManager userManager)
    {
        _sessionManager = sessionManager;
        _userManager = userManager;
    }

    /// <summary>
    /// Gets who can be cast as, and what is chosen now.
    /// </summary>
    /// <returns>The users and Chromecasts; no users when this is turned off.</returns>
    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public ActionResult<CastAsInfo> Get()
    {
        var me = CallerId;
        var chromecasts = _sessionManager.Sessions
            .SelectMany(s => s.SessionControllers.OfType<ChromecastSessionController>().Select(c => (Session: s, Controller: c)))
            .Where(x => x.Controller.IsSessionActive)
            .Select(x => new CastAsChromecast
            {
                SessionId = x.Session.Id,
                Name = x.Session.DeviceName,
                UserId = x.Controller.GetCastAs(me)?.UserId.ToString("N", CultureInfo.InvariantCulture),
                PlayingAs = x.Controller.PlayingAsUserId is var user && user != Guid.Empty && user != me ? _userManager.GetUserById(user)?.Username : null
            })
            .ToList();

        return Ok(new CastAsInfo
        {
            Users = Plugin.Instance?.Configuration.CastAsMenu == true
                ? _userManager.GetUsers()
                    .Where(u => CanCastAs(u, me))
                    .OrderBy(u => u.Username, StringComparer.CurrentCultureIgnoreCase)
                    .Select(u => new CastAsUser { Id = u.Id.ToString("N", CultureInfo.InvariantCulture), Name = u.Username })
                    .ToList()
                : [],
            Chromecasts = chromecasts
        });
    }

    /// <summary>
    /// Chooses who the caller casts as on a Chromecast, until they disconnect from it.
    /// </summary>
    /// <param name="sessionId">The Chromecast's session.</param>
    /// <param name="userId">The user to cast as; leave out for the caller themselves.</param>
    /// <returns>204, 400 for a user that can't be cast as, or 404 for an unknown Chromecast.</returns>
    [HttpPost("{sessionId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult Set([FromRoute] string sessionId, [FromQuery] Guid? userId)
    {
        var controller = _sessionManager.Sessions
            .FirstOrDefault(s => s.Id == sessionId)?
            .SessionControllers.OfType<ChromecastSessionController>().FirstOrDefault();
        if (controller is null || Plugin.Instance?.Configuration.CastAsMenu != true)
        {
            return NotFound();
        }

        var me = CallerId;
        if (me == Guid.Empty || (userId is { } id && id != Guid.Empty && (_userManager.GetUserById(id) is not { } user || !CanCastAs(user, me))))
        {
            return BadRequest();
        }

        controller.SetCastAs(me, userId ?? Guid.Empty);
        return NoContent();
    }

    private Guid CallerId => Guid.TryParse(User.FindFirstValue("Jellyfin-UserId"), out var id) ? id : Guid.Empty;

    private static bool CanCastAs(User user, Guid me) => user.Id != me && !user.HasPermission(PermissionKind.IsDisabled);
}

/// <summary>What the "Cast as" choice needs to know.</summary>
public class CastAsInfo
{
    /// <summary>Gets or sets the users that can be cast as.</summary>
    public IReadOnlyList<CastAsUser> Users { get; set; } = [];

    /// <summary>Gets or sets the Chromecasts in the cast menu.</summary>
    public IReadOnlyList<CastAsChromecast> Chromecasts { get; set; } = [];
}

/// <summary>A user that can be cast as.</summary>
public class CastAsUser
{
    /// <summary>Gets or sets the user's id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the user's name.</summary>
    public string Name { get; set; } = string.Empty;
}

/// <summary>A Chromecast, and who the caller casts as on it.</summary>
public class CastAsChromecast
{
    /// <summary>Gets or sets the id of its session.</summary>
    public string SessionId { get; set; } = string.Empty;

    /// <summary>Gets or sets its name in the cast menu.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the id of the user chosen to cast as, or null for the caller.</summary>
    public string? UserId { get; set; }

    /// <summary>Gets or sets the name of the user whose account is used for what is playing, if not the caller.</summary>
    public string? PlayingAs { get; set; }
}
