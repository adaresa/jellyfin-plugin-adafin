using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Extensions.Json;
using Jellyfin.Plugin.Adafin.ContinueWatching;
using Jellyfin.Plugin.Adafin.Manhwa;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.TV;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;

namespace Jellyfin.Plugin.Adafin.Home;

/// <summary>The admin's on/off switch for the Home feed, read on every request.</summary>
public sealed class HomeSwitch(Func<bool> enabled)
{
    public bool Enabled => enabled();
}

/// <summary>
/// Home's Continue and New for you for one user (<c>docs/api.md</c>): the same Jellyfin queries the app makes on the
/// device, run in-process as the caller, plus the plugin's own manhwa library and the Continue Watching rule. The
/// two feeds share one set of lookups: requests a moment apart (the app asks both at once) reuse it, and any change
/// to the user's watch or read state drops it.
/// </summary>
public sealed class HomeFeedService
{
    public const int VideoLimit = 20;
    public const int RecentlyPlayedLimit = 60;
    public const int LatestLimit = 80;
    public static readonly TimeSpan NextUpCutoff = TimeSpan.FromDays(90);
    public static readonly TimeSpan SharedFor = TimeSpan.FromSeconds(2);

    /// <summary>What the cards get: the fields, images and user data the app asks Jellyfin for.</summary>
    private static DtoOptions CardOptions => new(false)
    {
        Fields = [ItemFields.DateCreated, ItemFields.PrimaryImageAspectRatio],
        ImageTypes = [ImageType.Primary, ImageType.Backdrop, ImageType.Thumb],
        ImageTypeLimit = 1,
        EnableImages = true,
        EnableUserData = true,
    };

    private static DtoOptions LeanOptions => new(false) { EnableImages = false, EnableUserData = false };

    private readonly ILibraryManager _library;
    private readonly ITVSeriesManager _tv;
    private readonly IUserDataManager _userData;
    private readonly IDtoService _dto;
    private readonly ManhwaCatalog _catalog;
    private readonly ManhwaSwitch _manhwa;
    private readonly TileService _tiles;
    private readonly PlaybackTracker _tracker;
    private readonly ContinueWatchingSwitch _continueWatching;
    private readonly HomeHides _hides;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<Guid, (long At, Lazy<Task<Sources>> Value)> _shared = new();

    public HomeFeedService(ILibraryManager library, ITVSeriesManager tv, IUserDataManager userData, IDtoService dto,
        ManhwaCatalog catalog, ManhwaSwitch manhwa, TileService tiles, PlaybackTracker tracker, ContinueWatchingSwitch continueWatching,
        HomeHides hides, TimeProvider clock)
    {
        _library = library;
        _tv = tv;
        _userData = userData;
        _dto = dto;
        _catalog = catalog;
        _manhwa = manhwa;
        _tiles = tiles;
        _tracker = tracker;
        _continueWatching = continueWatching;
        _hides = hides;
        _clock = clock;
        // Progress, played state and favourites all pass through user data.
        _userData.UserDataSaved += (_, saved) => Forget(saved.UserId);
    }

    private sealed record Sources(VideoSources Video, IReadOnlyDictionary<Guid, BaseItem> Items, IReadOnlyList<LibrarySeriesDto> Manhwa, DateTime Now);

    public async Task<JsonObject> ContinueAsync(User user)
    {
        var sources = await SourcesFor(user).ConfigureAwait(false);
        var hides = _hides.List(user.Id);
        var entries = HomeMerge.Continue(sources.Video, sources.Manhwa,
            hides.Count == 0 ? null : entry => hides.Any(hide => hide.Covers(entry)));
        return Document(entries, sources, user);
    }

    public async Task<JsonObject> NewAsync(User user)
    {
        var sources = await SourcesFor(user).ConfigureAwait(false);
        return Document(HomeMerge.New(sources.Video, sources.Manhwa, sources.Now), sources, user);
    }

    /// <summary>Drops the shared lookups of one user, so the next request reads afresh.</summary>
    public void Forget(Guid user) => _shared.TryRemove(user, out _);

    private async Task<Sources> SourcesFor(User user)
    {
        var shared = _shared.AddOrUpdate(user.Id, _ => Fresh(user),
            (_, known) => _clock.GetElapsedTime(known.At) < SharedFor ? known : Fresh(user));
        try
        {
            return await shared.Value.Value.ConfigureAwait(false);
        }
        catch
        {
            _shared.TryRemove(new KeyValuePair<Guid, (long, Lazy<Task<Sources>>)>(user.Id, shared));
            throw;
        }
    }

    private (long, Lazy<Task<Sources>>) Fresh(User user) =>
        (_clock.GetTimestamp(), new Lazy<Task<Sources>>(() => ReadAsync(user), LazyThreadSafetyMode.ExecutionAndPublication));

    /// <summary>The lookups, each on its own: they run at once, as the app's requests did.</summary>
    private async Task<Sources> ReadAsync(User user)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var ancestors = VisibleLibraries(user);

        var resumeTask = Task.Run(() =>
        {
            var found = _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
                OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
                IsResumable = true,
                Recursive = true,
                IsVirtualItem = false,
                CollapseBoxSetItems = false,
                AncestorIds = ancestors,
                // The rule filters before the limit, as it does for Jellyfin's Resume route.
                Limit = _continueWatching.Enabled ? null : VideoLimit,
                DtoOptions = LeanOptions,
            });
            return _continueWatching.Enabled
                ? found.Where(item => !_tracker.ShouldHide(user.Id, item.Id)).Take(VideoLimit).ToList()
                : found;
        });

        var nextUpTask = Task.Run(() => _tv.GetNextUp(new NextUpQuery
        {
            User = user,
            Limit = VideoLimit,
            NextUpDateCutoff = now - NextUpCutoff,
            EnableResumable = false,
            EnableRewatching = false,
            EnableTotalRecordCount = false,
        }, LeanOptions).Items);

        var recentlyPlayedTask = Task.Run(() => _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            IsPlayed = true,
            Recursive = true,
            Limit = RecentlyPlayedLimit,
            DtoOptions = LeanOptions,
        }));

        // New for you's candidates: unwatched episodes young enough to count as new.
        var latestTask = Task.Run(() => _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
            IsPlayed = false,
            IsVirtualItem = false,
            Recursive = true,
            MinDateCreated = now - HomeMerge.NewMaxAge,
            AncestorIds = ancestors,
            Limit = LatestLimit,
            DtoOptions = LeanOptions,
        }));

        var favoritesTask = Task.Run(() => _library.GetItemIds(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Series],
            IsFavorite = true,
            Recursive = true,
        }).ToHashSet());

        var manhwaTask = Task.Run(() => _manhwa.Enabled
            ? _catalog.Library(user).Where(series => series.Chapters.Count > 0)
                .Select(series => ManhwaDocuments.LibraryEntry(series, Facts)).ToArray()
            : []);

        await Task.WhenAll(resumeTask, nextUpTask, recentlyPlayedTask, latestTask, favoritesTask, manhwaTask).ConfigureAwait(false);
        var (resume, nextUp, recentlyPlayed, latest) = (resumeTask.Result, nextUpTask.Result, recentlyPlayedTask.Result, latestTask.Result);
        var favorites = favoritesTask.Result;
        var manhwa = manhwaTask.Result;

        var items = new Dictionary<Guid, BaseItem>();
        foreach (var item in resume.Concat(nextUp).Concat(recentlyPlayed).Concat(latest)) items.TryAdd(item.Id, item);
        var played = _userData.GetUserDataBatch(resume.Concat(recentlyPlayed).DistinctBy(item => item.Id).ToArray(), user);
        VideoItem Video(BaseItem item) => new(
            item.Id,
            item is Episode { SeriesId: var series } && series != Guid.Empty ? series : null,
            played.TryGetValue(item.Id, out var data) && data.LastPlayedDate is { } at ? Utc(at) : null,
            Utc(item.DateCreated));

        return new Sources(
            new VideoSources(resume.Select(Video).ToArray(), nextUp.Select(Video).ToArray(),
                recentlyPlayed.Select(Video).ToArray(), latest.Select(Video).ToArray(), favorites),
            items, manhwa, now);
    }

    private ChapterFacts? Facts(ChapterSource chapter) => chapter.Path is { } path ? _tiles.Facts(chapter.Id, path) : null;

    /// <summary>
    /// The libraries to ask when the user keeps some out of "latest" (as Jellyfin's Resume route does); empty for all.
    /// </summary>
    private Guid[] VisibleLibraries(User user)
    {
        var excluded = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes);
        if (excluded.Length == 0) return [];
        return _library.GetUserRootFolder().GetChildren(user, true)
            .Where(item => item is Folder && !excluded.Contains(item.Id))
            .Select(item => item.Id)
            .ToArray();
    }

    /// <summary>The feed document: the cards' items built as the user in one pass, each entry as the app reads it.</summary>
    private JsonObject Document(List<HomeEntry> entries, Sources sources, User user)
    {
        var wanted = entries.OfType<VideoEntry>()
            .SelectMany(entry => entry.Play is { } play ? new[] { entry.Item, play } : [entry.Item])
            .Distinct()
            .Where(sources.Items.ContainsKey)
            .Select(id => sources.Items[id])
            .ToArray();
        var dtos = wanted.Length == 0 ? [] : _dto.GetBaseItemDtos(wanted, CardOptions, user);
        var byId = dtos.ToDictionary(dto => dto.Id, dto => JsonSerializer.SerializeToNode(dto, JsonDefaults.PascalCaseOptions)!);

        var list = new JsonArray();
        foreach (var entry in entries)
        {
            JsonObject node;
            switch (entry)
            {
                case VideoEntry video when byId.TryGetValue(video.Item, out var item):
                    node = new JsonObject { ["kind"] = "jellyfin", ["item"] = item.DeepClone() };
                    if (video.Play is { } play && byId.TryGetValue(play, out var playing)) node["play"] = playing.DeepClone();
                    if (video.NextUp) node["nextUp"] = true;
                    break;
                case ManhwaEntry manhwa:
                    node = new JsonObject
                    {
                        ["kind"] = "manhwa",
                        ["series"] = JsonSerializer.SerializeToNode(manhwa.Series, ManhwaDocuments.Json),
                    };
                    break;
                default:
                    continue;
            }
            if (Time(entry.ActivityAt) is { } activity) node["activityAt"] = activity;
            if (entry.NewCount is > 0) node["newCount"] = entry.NewCount;
            if (Time(entry.NewAt) is { } added) node["newAt"] = added;
            list.Add(node);
        }
        return new JsonObject { ["entries"] = list };
    }

    private static string? Time(DateTime? value) =>
        HomeMerge.Ms(value)?.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };
}
