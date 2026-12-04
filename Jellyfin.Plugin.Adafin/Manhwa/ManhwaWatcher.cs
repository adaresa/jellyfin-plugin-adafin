using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>Reads the manhwa switches per call, so the dashboard takes effect without a restart.</summary>
public sealed class ManhwaSwitch(Func<bool> enabled, Func<bool> preRender)
{
    public bool Enabled => enabled();

    public bool PreRender => enabled() && preRender();
}

/// <summary>
/// Follows library changes: a chapter added is queued to be rendered ahead, a changed one already in the cache is
/// rendered again (its old tiles are dropped), a removed one loses its tiles. Handlers only queue work, so scans
/// never wait on rendering.
/// </summary>
public sealed class ManhwaWatcher(ILibraryManager libraryManager, TileService tiles, ManhwaSwitch switches) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemAdded += OnAdded;
        libraryManager.ItemUpdated += OnUpdated;
        libraryManager.ItemRemoved += OnRemoved;
        tiles.Start(() => switches.PreRender);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemAdded -= OnAdded;
        libraryManager.ItemUpdated -= OnUpdated;
        libraryManager.ItemRemoved -= OnRemoved;
        return Task.CompletedTask;
    }

    internal void OnAdded(object? sender, ItemChangeEventArgs e)
    {
        if (switches.PreRender && ManhwaCatalog.IsChapter(e.Item)) tiles.Enqueue(e.Item.Id, e.Item.Path);
    }

    internal void OnUpdated(object? sender, ItemChangeEventArgs e)
    {
        if (switches.PreRender && ManhwaCatalog.IsChapter(e.Item) && tiles.IsCached(e.Item.Id)) tiles.Enqueue(e.Item.Id, e.Item.Path);
    }

    internal void OnRemoved(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not null && tiles.IsCached(e.Item.Id)) _ = Task.Run(() => tiles.Remove(e.Item.Id));
    }
}
