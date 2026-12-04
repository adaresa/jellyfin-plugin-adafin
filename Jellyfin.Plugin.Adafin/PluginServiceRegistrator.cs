using Jellyfin.Plugin.Adafin.ContinueWatching;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Events.Session;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Jellyfin.Plugin.Adafin;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        // Continue Watching is always wired and reads its switch per call, so turning it on or off needs no restart.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new ContinueWatchingSwitch(() => Plugin.CurrentConfiguration.ContinueWatchingEnabled));
        services.AddSingleton<PlaybackTracker>();
        services.AddSingleton<IEventConsumer<PlaybackStartEventArgs>>(provider => provider.GetRequiredService<PlaybackTracker>());
        services.AddSingleton<IEventConsumer<PlaybackProgressEventArgs>>(provider => provider.GetRequiredService<PlaybackTracker>());
        services.AddSingleton<IEventConsumer<PlaybackStopEventArgs>>(provider => provider.GetRequiredService<PlaybackTracker>());
        services.AddSingleton<IEventConsumer<SessionEndedEventArgs>>(provider => provider.GetRequiredService<PlaybackTracker>());
        services.AddSingleton<ResumeFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<ResumeFilter>(int.MinValue));
    }
}
