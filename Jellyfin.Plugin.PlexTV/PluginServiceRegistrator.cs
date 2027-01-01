using Jellyfin.Plugin.PlexTV.Api;
using Jellyfin.Plugin.PlexTV.Services;
using Jellyfin.Plugin.Shared.LiveTvRetry;
using Jellyfin.Plugin.Shared.Subtitles;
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
        serviceCollection.AddSingleton(new StreamSource
        {
            Name = "Plex",
            UserAgent = () => PlexClient.UserAgent,
            CaptureFolder = "plextv-capture",
            Sanitize = PlexClient.Sanitize,
            VideoMode = () => Plugin.Instance?.Configuration.VideoMode,
            CaptureStreams = () => Plugin.Instance?.Configuration.CaptureStreams == true,
            PrepareRequest = RegionRouting.Apply,
            TooManyRequests = PlexClient.TooManyRequests
        });
        serviceCollection.AddSingleton<StreamRemuxer>();
        serviceCollection.AddSingleton<FirstOpen>();
        serviceCollection.AddSingleton(new SubtitleStore(() => Plugin.Instance?.StateFile("subtitles.json")));
        StreamStats.Location = () => Plugin.Instance!.StateFile("stream-stats.json");
        serviceCollection.AddSingleton<GuideRefresher>();
        serviceCollection.AddSingleton<LiveTvRegistrar>();
        serviceCollection.AddHostedService<LiveTvStartup>();
        serviceCollection.AddSingleton(new RecordingSubtitlesOptions
        {
            Enabled = () => Plugin.Instance?.Configuration.SaveRecordingSubtitles == true,
            Folder = () => Path.Combine(Plugin.Instance!.StateFolder, "recording-subtitles"),
            Note = (message, channel, problem) => Activity.Add(problem ? ActivityKind.Warning : ActivityKind.Stream, message, channel)
        });
        serviceCollection.AddHostedService<RecordingSubtitles>();

        // Keeps a browser's retry of one of the plugin's channels from turning into a full re-encode.
        var retry = new CopyOnRetryFilter(LiveTvRegistrar.PlaylistPath, (message, channel) => Activity.Add(ActivityKind.Stream, message, channel));

        // Stops a re-encode the server can't do in real time, and shows that viewer a message. After the one above, as that
        // can turn a re-encode into a copy.
        var heavy = new TooHeavyFilter(new TooHeavyOptions
        {
            PlaylistPath = LiveTvRegistrar.PlaylistPath,
            Enabled = () => Plugin.Instance?.Configuration.StopHeavyTranscodes == true,
            Logo = (services, name) => services.GetRequiredService<ChannelStore>().GetChannels()
                .FirstOrDefault(c => string.Equals(PlexController.Listed(c.Name), PlexController.Listed(name), StringComparison.OrdinalIgnoreCase)) is { } channel
                    ? ChannelLogos.Card(channel)
                    : null,
            Memory = () => Plugin.Instance?.StateFile("too-heavy.json"),
            Report = (message, channel) => Activity.Add(ActivityKind.Warning, message, channel)
        });
        serviceCollection.Configure<MvcOptions>(o =>
        {
            o.Filters.Add(retry);
            o.Filters.Add(heavy);
        });
    }
}
