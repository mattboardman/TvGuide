#nullable enable

using MediaBrowser.Controller;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.TvGuide;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<ChannelManager>();
        serviceCollection.AddSingleton<ScheduleGenerator>();
        serviceCollection.AddSingleton<HlsManager>();
        serviceCollection.AddSingleton<SubtitleNormalizer>();
        serviceCollection.AddSingleton<TvGuideSubtitleService>();
        serviceCollection.AddSingleton<SuggestionService>();
        serviceCollection.AddSingleton<TvGuideService>();
        serviceCollection.AddSingleton<ILiveTvService>(
            serviceProvider => serviceProvider.GetRequiredService<TvGuideService>());
    }
}
