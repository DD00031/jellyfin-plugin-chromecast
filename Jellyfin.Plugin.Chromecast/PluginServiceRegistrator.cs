using Jellyfin.Plugin.Chromecast.Discovery;
using Jellyfin.Plugin.Chromecast.Session;
using Jellyfin.Plugin.Chromecast.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Chromecast;

/// <summary>
/// Registers the background service that discovers Chromecast devices and exposes them as
/// controllable Jellyfin sessions.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ManualDevices>();
        serviceCollection.AddHostedService<ChromecastHost>();
        serviceCollection.AddSingleton<IWebSocketListener, RemoteControlListener>();
        serviceCollection.AddSingleton<IStartupFilter, SubtitleTimingFilter>();
        serviceCollection.AddSingleton<IStartupFilter, ReceiverReportFilter>();
        serviceCollection.AddSingleton<IStartupFilter, ReadyScreenFilter>();
        serviceCollection.AddSingleton<IStartupFilter, RemoteScreenFilter>();
    }
}
