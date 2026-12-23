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
    /// <summary>New for you's candidates, across the shows followed.</summary>
    public const int LatestLimit = 200;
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

    /// <summary>
    /// For lookups whose items become cards: Jellyfin leaves an item's pictures out when it is read without images,
    /// and <see cref="CardOptions"/> cannot bring them back.
    /// </summary>
    private static DtoOptions CardLookupOptions => new(false) { EnableImages = true, EnableUserData = false };

    private readonly ILibraryManager _library;
    private readonly ITVSeriesManager _tv;
    private readonly IUserDataManager _userData;
    private readonly IDtoService _dto;
    private readonly ManhwaCatalog _catalog;
    private readonly ManhwaSwitch _manhwa;
    private readonly TileService _tiles;
    private readonly ContinueRule _rule;
    private readonly ContinueWatchingSwitch _continueWatching;
    private readonly HomeHides _hides;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<(Guid User, string Excluded), (long At, Lazy<Task<Sources>> Value)> _shared = new();

    public HomeFeedService(ILibraryManager library, ITVSeriesManager tv, IUserDataManager userData, IDtoService dto,
        ManhwaCatalog catalog, ManhwaSwitch manhwa, TileService tiles, ContinueRule rule, ContinueWatchingSwitch continueWatching,
        HomeHides hides, TimeProvider clock)
    {
        _library = library;
        _tv = tv;
        _userData = userData;
        _dto = dto;
        _catalog = catalog;
        _manhwa = manhwa;
        _tiles = tiles;
        _rule = rule;
        _continueWatching = continueWatching;
        _hides = hides;
        _clock = clock;
        // Progress, played state and favourites all pass through user data.
        _userData.UserDataSaved += (_, saved) => Forget(saved.UserId);
    }

    private sealed record Sources(VideoSources Video, IReadOnlyDictionary<Guid, BaseItem> Items, IReadOnlyList<LibrarySeriesDto> Manhwa, DateTime Now);

    /// <param name="excludeLibraries">Libraries the app hides: New for you leaves out their episodes, as the app's own merge did.</param>
    public async Task<JsonObject> ContinueAsync(User user, IReadOnlyCollection<Guid> excludeLibraries)
    {
        var sources = await SourcesFor(user, excludeLibraries).ConfigureAwait(false);
        var hides = _hides.List(user.Id);
        var entries = HomeMerge.Continue(sources.Video, sources.Manhwa,
            hides.Count == 0 ? null : entry => hides.Any(hide => hide.Covers(entry)));
        return Document(entries, sources, user);
    }

    /// <inheritdoc cref="ContinueAsync"/>
    public async Task<JsonObject> NewAsync(User user, IReadOnlyCollection<Guid> excludeLibraries)
    {
        var sources = await SourcesFor(user, excludeLibraries).ConfigureAwait(false);
        return Document(HomeMerge.New(sources.Video, sources.Manhwa, sources.Now), sources, user);
    }

    /// <summary>Sets of lookups held, for tests.</summary>
    internal int SharedCount => _shared.Count;

    /// <summary>Drops the shared lookups of one user, so the next request reads afresh.</summary>
    public void Forget(Guid user)
    {
        foreach (var key in _shared.Keys)
            if (key.User == user) _shared.TryRemove(key, out _);
    }

    /// <summary>The lookups, shared by requests a moment apart that ask for the same user and libraries.</summary>
    private async Task<Sources> SourcesFor(User user, IReadOnlyCollection<Guid> excludeLibraries)
    {
        var excluded = excludeLibraries.Distinct().Order().ToArray();
        var key = (user.Id, string.Join(',', excluded.Select(ManhwaDocuments.Id)));
        var fresh = false;
        var shared = _shared.AddOrUpdate(key, _ => Fresh(), (_, known) => Live(known) ? known : Fresh());
        if (fresh) Sweep();
        try
        {
            return await shared.Value.Value.ConfigureAwait(false);
        }
        catch
        {
            _shared.TryRemove(new KeyValuePair<(Guid, string), (long, Lazy<Task<Sources>>)>(key, shared));
            throw;
        }

        (long, Lazy<Task<Sources>>) Fresh()
        {
            fresh = true;
            return (_clock.GetTimestamp(), new Lazy<Task<Sources>>(() => ReadAsync(user, excluded), LazyThreadSafetyMode.ExecutionAndPublication));
        }
    }

    private bool Live((long At, Lazy<Task<Sources>> Value) shared) => _clock.GetElapsedTime(shared.At) < SharedFor;

    /// <summary>Drops lookups past their moment, so a user who has left Home holds nothing.</summary>
    private void Sweep()
    {
        foreach (var (key, shared) in _shared)
            if (!Live(shared)) _shared.TryRemove(new KeyValuePair<(Guid, string), (long, Lazy<Task<Sources>>)>(key, shared));
    }

    /// <summary>
    /// The lookups. Those that need nothing else run at once, as the app's requests did; New for you's candidates
    /// follow, since they are asked only of the shows the user follows.
    /// </summary>
    private async Task<Sources> ReadAsync(User user, IReadOnlyCollection<Guid> excludeLibraries)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        var latestExcludes = user.GetPreferenceValues<Guid>(PreferenceKind.LatestItemExcludes);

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
                AncestorIds = VisibleLibraries(user, latestExcludes),
                // The rule filters before the limit, as it does for Jellyfin's Resume route.
                Limit = _continueWatching.Enabled ? null : VideoLimit,
                DtoOptions = CardLookupOptions,
            });
            if (!_continueWatching.Enabled) return found;
            var hidden = _rule.Hidden(user.Id, found.Select(item => (item.Id, (item as Episode)?.SeriesId)).ToArray());
            return found.Where(item => !hidden.Contains(item.Id)).Take(VideoLimit).ToList();
        });

        var nextUpTask = Task.Run(() =>
        {
            var found = _tv.GetNextUp(new NextUpQuery
            {
                User = user,
                Limit = VideoLimit,
                NextUpDateCutoff = now - NextUpCutoff,
                EnableResumable = false,
                EnableRewatching = false,
                EnableTotalRecordCount = false,
            }, CardLookupOptions).Items;
            if (!_continueWatching.Enabled) return found;
            var held = _rule.HeldShows(user.Id, found.OfType<Episode>().Select(episode => episode.SeriesId));
            return found.Where(item => item is not Episode episode || !held.Contains(episode.SeriesId)).ToList();
        });

        var recentlyPlayedTask = Task.Run(() => _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            OrderBy = [(ItemSortBy.DatePlayed, SortOrder.Descending)],
            IsPlayed = true,
            Recursive = true,
            Limit = RecentlyPlayedLimit,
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

        await Task.WhenAll(resumeTask, nextUpTask, recentlyPlayedTask, favoritesTask).ConfigureAwait(false);
        var (resume, nextUp, recentlyPlayed, favorites) = (resumeTask.Result, nextUpTask.Result, recentlyPlayedTask.Result, favoritesTask.Result);

        // New for you's candidates: unwatched episodes, young enough to be new, of the shows the merge counts as
        // followed. Asked of those shows alone, so no other show's bulk import can crowd them out.
        var followed = resume.Concat(nextUp).Concat(recentlyPlayed).OfType<Episode>()
            .Select(episode => episode.SeriesId).Concat(favorites)
            .Where(series => series != Guid.Empty).Distinct().ToArray();
        var hidden = latestExcludes.Concat(excludeLibraries).Distinct().ToArray();
        if (followed.Length > 0 && hidden.Length > 0)
        {
            // Every library kept out leaves no shows to ask: empty ancestors would mean no library filter at all.
            var visible = VisibleLibraries(user, hidden);
            followed = visible.Length == 0 ? [] : _library.GetItemIds(new InternalItemsQuery(user)
            {
                IncludeItemTypes = [BaseItemKind.Series],
                ItemIds = followed,
                AncestorIds = visible,
                Recursive = true,
            }).ToArray();
        }
        var latest = followed.Length == 0 ? [] : _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = [BaseItemKind.Episode],
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending)],
            IsPlayed = false,
            IsVirtualItem = false,
            Recursive = true,
            MinDateCreated = now - HomeMerge.NewMaxAge,
            AncestorIds = followed,
            Limit = LatestLimit,
            DtoOptions = CardLookupOptions,
        });
        var manhwa = await manhwaTask.ConfigureAwait(false);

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
    /// The user's libraries without <paramref name="excluded"/>, to ask when some are kept out (as Jellyfin's Resume
    /// route does with "latest" excludes); empty, for all, when none are.
    /// </summary>
    private Guid[] VisibleLibraries(User user, IReadOnlyCollection<Guid> excluded)
    {
        if (excluded.Count == 0) return [];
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
