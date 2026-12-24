using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Chromecast.Web;

/// <summary>
/// Adds the scripts of <see cref="RemoteScreen"/> to the web client's page as it is served, when turned on.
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
            app.Use((context, rest) => InvokeAsync(context, rest, Plugin.Instance?.Configuration.RemoteScreen, Plugin.Instance?.Configuration.CastAsMenu ?? false));
            next(app);
        };

    internal Task InvokeAsync(HttpContext context, Func<Task> next, string? look, bool castAs)
        => (RemoteScreen.IsOn(look) || castAs) && HttpMethods.IsGet(context.Request.Method) && RemoteScreen.IsPage(context.Request.Path.Value)
            ? ResponseRewriter.RewriteAsync(
                context,
                next,
                html => RemoteScreen.AddTo(html, look, castAs),
                ex => _logger.LogWarning(ex, "Could not add the Chromecast plugin's scripts to the web client"))
            : next();
}
