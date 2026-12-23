using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Applies <see cref="SubtitleTiming"/> to the WebVTT files a cast's receiver downloads. Only
/// requests carrying the token of a receiver this plugin opened are touched; everything else goes
/// straight through.
/// </summary>
public sealed partial class SubtitleTimingFilter : IStartupFilter
{
    private readonly ILogger<SubtitleTimingFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitleTimingFilter"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public SubtitleTimingFilter(ILogger<SubtitleTimingFilter> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.Use(InvokeAsync);
            next(app);
        };

    /// <summary>The media source and track a subtitle request is for.</summary>
    /// <param name="path">The request path.</param>
    /// <returns>The track, or null if this isn't a WebVTT subtitle request.</returns>
    internal static (string MediaSourceId, int Index)? ParsePath(string? path)
    {
        if (path is null || !path.EndsWith("/Stream.vtt", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var match = SubtitlePath().Match(path);
        return match.Success && int.TryParse(match.Groups["index"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            ? (match.Groups["source"].Value, index)
            : null;
    }

    internal async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        if (ParsePath(context.Request.Path.Value) is not { } track
            || !HttpMethods.IsGet(context.Request.Method)
            || ReceiverReports.Find(context.Request.Query["ApiKey"].ToString()) is null)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // The address stays the same when the timing changes, so it must be fetched every time.
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });

        var offset = SubtitleTiming.GetOffset(track.MediaSourceId, track.Index);
        if (offset == 0)
        {
            await next().ConfigureAwait(false);
            return;
        }

        // A complete, uncompressed file is needed to change it.
        context.Request.Headers.Remove("Accept-Encoding");
        context.Request.Headers.Remove("Range");
        context.Request.Headers.Remove("If-Range");

        var body = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next().ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = body;
        }

        var content = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK)
        {
            try
            {
                content = Encoding.UTF8.GetBytes(SubtitleTiming.Shift(Encoding.UTF8.GetString(content), offset));
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.Remove("Accept-Ranges");
                context.Response.ContentLength = content.Length;
                _logger.LogInformation("Sent subtitle track {Index} to the Chromecast {Offset}", track.Index, SubtitleTiming.Describe(offset));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not change the subtitle timing, sending the subtitles as they are");
            }
        }

        await body.WriteAsync(content).ConfigureAwait(false);
    }

    [GeneratedRegex(@"/Videos/[^/]+/(?<source>[^/]+)/Subtitles/(?<index>\d+)/(?:\d+/)?Stream\.vtt$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SubtitlePath();
}
