using Jellyfin.Plugin.PlexTV.Services;
using Jellyfin.Plugin.Shared.LiveTvRetry;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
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

        // Keeps a browser's retry of one of the plugin's channels from turning into a full re-encode.
        var retry = new CopyOnRetryFilter(LiveTvRegistrar.PlaylistPath, (message, channel) => Activity.Add(ActivityKind.Stream, message, channel));
        serviceCollection.Configure<MvcOptions>(o => o.Filters.Add(retry));
    }
}
