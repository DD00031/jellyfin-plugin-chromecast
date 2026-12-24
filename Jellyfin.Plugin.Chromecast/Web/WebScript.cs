using System;
using System.IO;
using System.Security.Cryptography;

namespace Jellyfin.Plugin.Chromecast.Web;

/// <summary>
/// A script of the plugin that runs in Jellyfin's web client.
/// </summary>
internal sealed class WebScript
{
    private readonly Lazy<byte[]> _content;
    private readonly Lazy<string> _hash;
    private readonly string _path;

    /// <summary>
    /// Initializes a new instance of the <see cref="WebScript"/> class.
    /// </summary>
    /// <param name="file">The name of the file in the plugin.</param>
    /// <param name="path">Where it is served, below <c>/Chromecast/</c>.</param>
    public WebScript(string file, string path)
    {
        _path = path;
        _content = new(() => Read(file));
        _hash = new(() => Convert.ToHexString(SHA256.HashData(Content))[..12].ToLowerInvariant());
    }

    /// <summary>Gets the script.</summary>
    public byte[] Content => _content.Value;

    /// <summary>
    /// The element that loads it. The address is relative to /web/, so it also works with a base
    /// URL. The hash makes browsers fetch a new version of the script and keep it otherwise.
    /// </summary>
    /// <param name="attributes">More attributes, or empty.</param>
    /// <returns>The element.</returns>
    public string Tag(string attributes = "")
        => $"<script defer src=\"../Chromecast/{_path}?v={_hash.Value}\"{(attributes.Length > 0 ? " " + attributes : string.Empty)}></script>";

    private static byte[] Read(string file)
    {
        using var stream = typeof(WebScript).Assembly.GetManifestResourceStream("Jellyfin.Plugin.Chromecast.Web." + file)
            ?? throw new InvalidOperationException(file + " is missing from the plugin");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
