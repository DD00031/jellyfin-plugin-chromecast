using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Chromecast.Web;

/// <summary>
/// Adds <see cref="RemoteScreen"/> to the web client's page as it is served, when it is turned on.
/// The file on disk stays as it is.
/// </summary>
public sealed class RemoteScreenFilter : IStartupFilter
{
    private readonly ILogger<RemoteScreenFilter> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteScreenFilter"/> class.
    /// </summary>
    /// <param name="logger">The logger.</param>
    public RemoteScreenFilter(ILogger<RemoteScreenFilter> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        => app =>
        {
            app.Use((context, rest) => InvokeAsync(context, rest, Plugin.Instance?.Configuration.RemoteScreen));
            next(app);
        };

    internal Task InvokeAsync(HttpContext context, Func<Task> next, string? look)
        => RemoteScreen.IsOn(look) && HttpMethods.IsGet(context.Request.Method) && RemoteScreen.IsPage(context.Request.Path.Value)
            ? ResponseRewriter.RewriteAsync(
                context,
                next,
                html => RemoteScreen.AddTo(html, look),
                ex => _logger.LogWarning(ex, "Could not add the Chromecast remote control to the web client"))
            : next();
}
