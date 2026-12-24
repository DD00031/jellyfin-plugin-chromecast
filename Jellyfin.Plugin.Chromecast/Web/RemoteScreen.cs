using System;

namespace Jellyfin.Plugin.Chromecast.Web;

/// <summary>
/// The plugin's additions to Jellyfin's web client, each a script added to its page: its own remote
/// control screen (<c>remote.js</c>), shown over the standard one while a Chromecast is being
/// controlled, and the "Cast as" choice in the cast menu (<c>castas.js</c>).
/// </summary>
internal static class RemoteScreen
{
    /// <summary>Leaves Jellyfin's own remote control in place.</summary>
    public const string Off = "off";

    /// <summary>The plugin's own look.</summary>
    public const string Artwork = "artwork";

    /// <summary>The look of the NeutralFin theme.</summary>
    public const string NeutralFin = "neutralfin";

    /// <summary>Gets the script of the remote control screen.</summary>
    public static WebScript Script { get; } = new("remote.js", "Remote/Script.js");

    /// <summary>Gets the script of the "Cast as" choice.</summary>
    public static WebScript CastAsScript { get; } = new("castas.js", "Remote/CastAs.js");

    /// <summary>
    /// Adds the scripts that are turned on to the web client's page.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <param name="look">The configured look of the remote control screen.</param>
    /// <param name="castAs">Whether the "Cast as" choice is turned on.</param>
    /// <returns>The page to send.</returns>
    public static string AddTo(string html, string? look, bool castAs)
    {
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (end < 0)
        {
            return html;
        }

        var scripts = (IsOn(look) ? Script.Tag($"data-look=\"{look}\"") : string.Empty)
            + (castAs ? CastAsScript.Tag() : string.Empty);
        return html.Insert(end, scripts);
    }

    /// <summary>Whether a look is one that shows the plugin's own screen.</summary>
    /// <param name="look">The configured look.</param>
    /// <returns>True if it is.</returns>
    public static bool IsOn(string? look) => look is Artwork or NeutralFin;

    /// <summary>Whether a request is for the web client's page.</summary>
    /// <param name="path">The request path.</param>
    /// <returns>True if it is.</returns>
    public static bool IsPage(string? path)
        => path is not null
            && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));
}
