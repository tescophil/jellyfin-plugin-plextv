using Jellyfin.Plugin.PlexTV.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PlexTV;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<PlexClient>();
        serviceCollection.AddSingleton<ChannelStore>();
        serviceCollection.AddSingleton<HealthChecker>();
        serviceCollection.AddSingleton<PlaylistBuilder>();
        serviceCollection.AddSingleton<GuideCache>();
        serviceCollection.AddSingleton<PlexService>();
        serviceCollection.AddSingleton<StreamRemuxer>();
        serviceCollection.AddSingleton<GuideRefresher>();
        serviceCollection.AddSingleton<LiveTvRegistrar>();
        serviceCollection.AddHostedService<LiveTvStartup>();
    }
}
