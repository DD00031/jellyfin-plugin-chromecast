using System;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Chromecast.Session;

/// <summary>
/// Keeps the meaningless playback reports described at <see cref="ReceiverReports"/> away from
/// Jellyfin. The receiver sends them to the server itself, so this is the only place to stop them.
/// Requests from anything but a receiver this plugin opened go straight through.
/// </summary>
public sealed partial class ReceiverReportFilter : IStartupFilter
{
    private readonly ILogger<ReceiverReportFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReceiverReportFilter"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public ReceiverReportFilter(ILogger<ReceiverReportFilter> logger)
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

    internal async Task InvokeAsync(HttpContext context, Func<Task> next)
    {
        var path = context.Request.Path.Value;
        if (path is null
            || !HttpMethods.IsPost(context.Request.Method)
            || !path.Contains("/Sessions/Playing", StringComparison.OrdinalIgnoreCase)
            || ReceiverReports.Find(GetToken(context.Request.Headers.Authorization.ToString())) is not { } reports)
        {
            await next().ConfigureAwait(false);
            return;
        }

        try
        {
            if (path.EndsWith("/Sessions/Playing", StringComparison.OrdinalIgnoreCase))
            {
                reports.Started((await ReadAsync(context.Request).ConfigureAwait(false)).ItemId);
            }
            else if (path.EndsWith("/Sessions/Playing/Stopped", StringComparison.OrdinalIgnoreCase))
            {
                reports.Stopped((await ReadAsync(context.Request).ConfigureAwait(false)).ItemId);
            }
            else if (path.EndsWith("/Sessions/Playing/Progress", StringComparison.OrdinalIgnoreCase))
            {
                var (itemId, position) = await ReadAsync(context.Request).ConfigureAwait(false);
                if (itemId != Guid.Empty && reports.IsMeaningless(itemId, position))
                {
                    // Answered like Jellyfin would, headers included, so the receiver's browser
                    // accepts it: it is a cross-origin request.
                    _logger.LogDebug("Ignored a playback report for {ItemId}, which isn't playing", itemId);
                    context.Response.Headers.AccessControlAllowOrigin = "*";
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or System.IO.IOException)
        {
            _logger.LogDebug(ex, "Could not read a playback report");
        }

        await next().ConfigureAwait(false);
    }

    /// <summary>The access token in Jellyfin's Authorization header.</summary>
    internal static string? GetToken(string? authorization)
        => authorization is not null && TokenPart().Match(authorization) is { Success: true } match ? match.Groups[1].Value : null;

    private static async Task<(Guid ItemId, double Position)> ReadAsync(HttpRequest request)
    {
        // Left readable for Jellyfin itself.
        request.EnableBuffering();
        try
        {
            using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted).ConfigureAwait(false);
            var root = body.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return (Guid.Empty, 0);
            }

            var itemId = root.TryGetProperty("ItemId", out var id) && id.ValueKind == JsonValueKind.String && Guid.TryParse(id.GetString(), out var parsed) ? parsed : Guid.Empty;
            var position = root.TryGetProperty("PositionTicks", out var ticks) && ticks.ValueKind == JsonValueKind.Number ? ticks.GetDouble() : 0;
            return (itemId, position);
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    [GeneratedRegex(@"\bToken=""?([^"",\s]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TokenPart();
}
