using Jellyfin.Plugin.Adafin.Api;
using Jellyfin.Plugin.Adafin.ContinueWatching;
using Jellyfin.Plugin.Adafin.Home;
using Jellyfin.Plugin.Adafin.Manhwa;
using Jellyfin.Plugin.Adafin.Notifications;
using Jellyfin.Plugin.Adafin.Seerr;
using Jellyfin.Plugin.Adafin.Web;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Events;
using MediaBrowser.Controller.Events.Session;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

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
        services.AddSingleton<ContinueRule>();
        services.AddSingleton<ResumeFilter>();
        services.AddSingleton<NextUpFilter>();
        services.Configure<MvcOptions>(options =>
        {
            options.Filters.AddService<ResumeFilter>(ResumeFilter.FilterOrder);
            options.Filters.AddService<NextUpFilter>();
        });

        // Manhwa is wired the same way: routes and the watcher read the switch per call.
        services.AddSingleton(new ManhwaSwitch(
            () => Plugin.CurrentConfiguration.ManhwaEnabled,
            () => Plugin.CurrentConfiguration.ManhwaPreRender));
        services.AddSingleton(provider => new TileCache(
            Path.Combine(provider.GetRequiredService<IApplicationPaths>().DataPath, "adafin", "manhwa-tiles"),
            () => Math.Max(1L, Plugin.CurrentConfiguration.ManhwaCacheSizeGb) * 1024 * 1024 * 1024,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<TileCache>>()));
        services.AddSingleton(provider => new TileService(
            provider.GetRequiredService<TileCache>(),
            Plugin.CurrentConfiguration.ManhwaRenderThreads,
            provider.GetRequiredService<ILogger<TileService>>()));
        services.AddSingleton<ManhwaCatalog>();
        services.AddHostedService<ManhwaWatcher>();

        // Adafin web: the app's browser build, the manhwa page, and the hook's script tag in Jellyfin web's page, switched per request.
        services.AddSingleton(new WebSwitch(
            () => Plugin.CurrentConfiguration.ManhwaEnabled,
            () => Plugin.CurrentConfiguration.WebHookEnabled,
            () => Plugin.CurrentConfiguration.WebHookLibraries,
            () => Plugin.CurrentConfiguration.WebAppEnabled));
        services.AddSingleton(WebApp.Embedded());
        services.AddSingleton<IStartupFilter, HookInjection>();
        // Only the browser app needs this way to Seerr, so it is closed while that app is.
        services.AddSingleton(new SeerrRelay(
            () => Plugin.CurrentConfiguration.WebAppEnabled ? CapabilitiesDocument.SeerrUrl(Plugin.CurrentConfiguration.SeerrUrl) : null,
            SeerrRelay.CreateClient()));

        // One card per title in Jellyfin's own home rows (Continue Watching and Reading, Recently Added in manhwa),
        // for every client, switched per call.
        services.AddSingleton(new ManhwaRowsSwitch(
            () => Plugin.CurrentConfiguration.ManhwaEnabled && Plugin.CurrentConfiguration.ManhwaRowsGrouped,
            () => Plugin.CurrentConfiguration.WebHookLibraries,
            () => Plugin.CurrentConfiguration.ContinueWatchingBySeries));
        services.AddSingleton<IManhwaRows, ManhwaRows>();
        services.AddSingleton<ManhwaRowsFilter>();
        services.Configure<MvcOptions>(options => options.Filters.AddService<ManhwaRowsFilter>(ManhwaRowsFilter.FilterOrder));

        // Home reads its switch per call too.
        services.AddSingleton(new HomeSwitch(() => Plugin.CurrentConfiguration.HomeEnabled));
        services.AddSingleton(provider => new HomeHides(
            Path.Combine(provider.GetRequiredService<IApplicationPaths>().DataPath, "adafin", "home-hides.json"),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<HomeHides>>()));
        services.AddSingleton<HomeFeedService>();

        // Notifications: library changes and reported requests are queued, and one worker decides and sends.
        services.AddSingleton(new NotificationSwitch(
            () => Plugin.CurrentConfiguration.NotificationsEnabled,
            () => CapabilitiesDocument.SeerrUrl(Plugin.CurrentConfiguration.SeerrUrl) is not null));
        services.AddSingleton(provider => new NotificationStore(
            Path.Combine(provider.GetRequiredService<IApplicationPaths>().DataPath, "adafin", "notifications.json"),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<NotificationStore>>()));
        services.AddSingleton(provider => new ExpoPush(
            () => provider.GetRequiredService<IHttpClientFactory>().CreateClient(NamedClient.Default),
            provider.GetRequiredService<NotificationStore>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<ExpoPush>>()));
        services.AddSingleton<NotificationAudience>();
        services.AddSingleton<NotificationService>();
        services.AddHostedService(provider => provider.GetRequiredService<NotificationService>());
    }
}
