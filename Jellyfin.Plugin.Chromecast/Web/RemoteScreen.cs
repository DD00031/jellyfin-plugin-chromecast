using System;
using System.IO;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.Chromecast.Web;

/// <summary>
/// The plugin's own remote control screen: a script (<c>remote.js</c>) added to Jellyfin's web
/// client, which shows it over the standard one while a Chromecast is being controlled.
/// </summary>
internal static class RemoteScreen
{
    /// <summary>Leaves Jellyfin's own remote control in place.</summary>
    public const string Off = "off";

    /// <summary>The plugin's own look.</summary>
    public const string Artwork = "artwork";

    /// <summary>The look of the NeutralFin theme.</summary>
    public const string NeutralFin = "neutralfin";

    private static readonly Lazy<byte[]> LazyScript = new(ReadScript);

    private static readonly Lazy<string> LazyHash = new(() => Convert.ToHexString(SHA256.HashData(Script))[..12].ToLowerInvariant());

    /// <summary>Gets the script.</summary>
    public static byte[] Script => LazyScript.Value;

    /// <summary>
    /// Adds the script to the web client's page.
    /// </summary>
    /// <param name="html">The page.</param>
    /// <param name="look">The configured look.</param>
    /// <returns>The page to send.</returns>
    public static string AddTo(string html, string? look)
    {
        var end = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        if (end < 0 || !IsOn(look))
        {
            return html;
        }

        // Relative to /web/, so it also works with a base URL. The hash makes browsers fetch a new
        // version of the script and keep it otherwise.
        return html.Insert(end, $"<script defer src=\"../Chromecast/Remote/Script.js?v={LazyHash.Value}\" data-look=\"{look}\"></script>");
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

    private static byte[] ReadScript()
    {
        using var stream = typeof(RemoteScreen).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Chromecast.Web.remote.js")
            ?? throw new InvalidOperationException("remote.js is missing from the plugin");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
