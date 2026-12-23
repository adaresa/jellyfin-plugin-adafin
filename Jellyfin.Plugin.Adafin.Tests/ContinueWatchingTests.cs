using System.Net.Http.Json;
using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.Adafin.ContinueWatching;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>The rule end to end: playback events in, filtered Resume rows out. Each test starts from empty state.</summary>
public sealed class ContinueWatchingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "adafin-cw-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestClock _clock = new();
    private readonly User _user = new("viewer", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly User _otherUser = new("other-viewer", "test-auth", "test-reset") { Id = Guid.NewGuid() };
    private readonly Episode _episode = new() { Id = Guid.NewGuid() };
    private readonly Episode _existingEpisode = new() { Id = Guid.NewGuid() };
    private readonly Dictionary<Guid, UserItemData> _data;
    private readonly IApplicationPaths _paths;
    private readonly IUserDataManager _userData;
    private readonly SessionInfo _session;
    private bool _enabled = true;
    private readonly PlaybackTracker _tracker;

    public ContinueWatchingTests()
    {
        Directory.CreateDirectory(_directory);
        _data = new()
        {
            [_episode.Id] = new() { Key = _episode.Id.ToString("N") },
            [_existingEpisode.Id] = new() { Key = _existingEpisode.Id.ToString("N"), PlaybackPositionTicks = Ticks(900) },
        };
        _paths = Proxy<IApplicationPaths>.Make((method, _) => method.Name == "get_DataPath" ? _directory : null);
        _userData = Proxy<IUserDataManager>.Make((method, arguments) => method.Name switch
        {
            "GetUserData" => _data[((BaseItem)arguments![1]!).Id],
            "GetResumeUserData" => null,
            _ => throw new InvalidOperationException("Unexpected user-data mutation or query: " + method.Name),
        });
        _session = new SessionInfo(null!, NullLogger.Instance) { Id = "device-session", UserId = _user.Id };
        _tracker = NewTracker();
    }

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static long Ticks(double seconds) => (long)(seconds * TimeSpan.TicksPerSecond);

    private ContinueWatchingSwitch Switch => new(() => _enabled);

    private readonly List<Episode> _library = [];
    private readonly HashSet<(Guid User, Guid Episode)> _played = [];
    private int _lookups;
    private EventHandler<UserDataSaveEventArgs>? _saved;
    private ContinueRule? _rule;

    /// <summary>The rule over the tracker, with a library of <see cref="_library"/> and per-user played state.</summary>
    private ContinueRule Rule() => _rule ??= NewRule();

    private ContinueRule NewRule()
    {
        var library = Proxy<ILibraryManager>.Make((method, arguments) =>
        {
            if (method.Name == "GetItemList")
                return _library.Where(episode => ((InternalItemsQuery)arguments![0]!).ItemIds.Contains(episode.Id)).Cast<BaseItem>().ToList();
            if (method.Name != "GetItemIds") throw new InvalidOperationException("Unexpected library call: " + method.Name);
            var query = (InternalItemsQuery)arguments![0]!;
            _lookups++;
            Assert.Equal([BaseItemKind.Episode], query.IncludeItemTypes);
            Assert.Equal(1, query.Limit);
            return _library
                .Where(episode => query.AncestorIds.Contains(episode.SeriesId) && !query.ExcludeItemIds.Contains(episode.Id))
                .Where(episode => query.IsPlayed != true || _played.Contains((query.User!.Id, episode.Id)))
                .Where(episode => query.ItemIds.Length == 0 || query.ItemIds.Contains(episode.Id))
                .Select(episode => episode.Id).Take(1).ToList();
        });
        var userData = Proxy<IUserDataManager>.Make((method, arguments) => method.Name == "add_UserDataSaved"
            ? _saved += (EventHandler<UserDataSaveEventArgs>)arguments![0]!
            : throw new InvalidOperationException(method.Name));
        var users = Proxy<IUserManager>.Make((method, arguments) => method.Name == "GetUserById"
            ? new[] { _user, _otherUser }.FirstOrDefault(user => user.Id == (Guid)arguments![0]!)
            : throw new InvalidOperationException(method.Name));
        return new ContinueRule(_tracker, library, users, userData, NullLogger<ContinueRule>.Instance);
    }

    /// <summary>An episode of <paramref name="show"/> in the library, not started.</summary>
    private Episode EpisodeOf(Guid show)
    {
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = show };
        _data[episode.Id] = new() { Key = episode.Id.ToString("N") };
        _library.Add(episode);
        return episode;
    }

    /// <summary><paramref name="item"/> played for <paramref name="seconds"/> by <paramref name="user"/>, then stopped.</summary>
    private void Try(BaseItem item, double seconds, User? user = null)
    {
        var who = user ?? _user;
        var stream = Guid.NewGuid().ToString("N");
        Run(_tracker.OnEvent(new PlaybackStartEventArgs { Item = item, Users = [who], Session = _session, PlaySessionId = stream, PlaybackPositionTicks = 0 }));
        for (var at = 10.0; at <= seconds; at += 10)
        {
            _clock.Seconds += 10;
            Run(_tracker.OnEvent(new PlaybackProgressEventArgs { Item = item, Users = [who], Session = _session, PlaySessionId = stream, PlaybackPositionTicks = Ticks(at) }));
        }
        _data[item.Id].PlaybackPositionTicks = Ticks(seconds);
    }

    private static (Guid, Guid?) Row(BaseItem item) => (item.Id, (item as Episode)?.SeriesId);

    private PlaybackTracker NewTracker() => new(_paths, _userData, _clock, NullLogger<PlaybackTracker>.Instance, Switch);

    private PlaybackStartEventArgs Start(BaseItem item, string stream = "first") => new()
        { Item = item, Users = [_user], Session = _session, PlaySessionId = stream, PlaybackPositionTicks = 0 };

    private PlaybackProgressEventArgs Progress(double position, bool automated = false, bool paused = false, string stream = "first", BaseItem? item = null) => new()
    {
        Item = item ?? _episode, Users = [_user], Session = _session, PlaySessionId = stream,
        PlaybackPositionTicks = Ticks(position), IsAutomated = automated, IsPaused = paused,
    };

    private PlaybackStopEventArgs Stop(double position, string stream = "first") => new()
        { Item = _episode, Users = [_user], Session = _session, PlaySessionId = stream, PlaybackPositionTicks = Ticks(position) };

    private static void Run(Task task) => task.GetAwaiter().GetResult();

    /// <summary>Three minutes of genuine playback of the episode on one stream.</summary>
    private void Qualify(PlaybackTracker tracker, string stream = "first")
    {
        Run(tracker.OnEvent(Start(_episode, stream)));
        for (var seconds = 10; seconds <= 180; seconds += 10)
        {
            _clock.Seconds += 10;
            Run(tracker.OnEvent(Progress(seconds, stream: stream)));
        }
        _data[_episode.Id].PlaybackPositionTicks = Ticks(180); // Jellyfin saves this before publishing progress.
    }

    /// <summary>The episode is pending (hidden) and the existing resume is admitted.</summary>
    private void StartBoth()
    {
        Run(_tracker.OnEvent(Start(_episode)));
        Run(_tracker.OnEvent(Start(_existingEpisode, "existing")));
    }

    [Fact]
    public void NewItemIsHiddenOnlyForItsUserAndExistingResumeIsKept()
    {
        StartBoth();
        Assert.True(_tracker.ShouldHide(_user.Id, _episode.Id));
        Assert.False(_tracker.ShouldHide(_otherUser.Id, _episode.Id));
        Assert.False(_tracker.ShouldHide(_user.Id, _existingEpisode.Id));
        Assert.Equal(Ticks(900), _data[_existingEpisode.Id].PlaybackPositionTicks);
    }

    [Fact]
    public void RepeatedShortTriesDoNotAccumulateAndSyntheticProgressIsIgnored()
    {
        for (var trial = 0; trial < 8; trial++)
        {
            Run(_tracker.OnEvent(Start(_episode)));
            _clock.Seconds += 1;
            Run(_tracker.OnEvent(Progress(1500)));
            _clock.Seconds += 30;
            Run(_tracker.OnEvent(Progress(1530, automated: true)));
            Run(_tracker.OnEvent(Stop(1530)));
            Assert.True(_tracker.ShouldHide(_user.Id, _episode.Id));
        }
    }

    [Fact]
    public void PaginationFillsGapsAndCountsOnlyVisibleItems()
    {
        StartBoth();
        var visible = Guid.NewGuid();
        var (args, result) = RunFilter(new ResumeFilter(Rule(), Switch), [_episode.Id, _existingEpisode.Id, visible]);
        Assert.Equal(0, (int)args["startIndex"]!);
        Assert.Null(args["limit"]);
        Assert.Equal(2, result.TotalRecordCount);
        Assert.Equal(1, result.StartIndex);
        Assert.Equal(visible, Assert.Single(result.Items).Id);
    }

    [Fact]
    public void SwitchedOffTheRuleRecordsNothingAndPassesResultsThrough()
    {
        _enabled = false;
        Run(_tracker.OnEvent(Start(_episode)));
        _enabled = true;
        Assert.False(_tracker.ShouldHide(_user.Id, _episode.Id));
        Assert.False(File.Exists(PlaybackTracker.StatePath(_paths)));

        Run(_tracker.OnEvent(Start(_episode)));
        _enabled = false;
        var (args, result) = RunFilter(new ResumeFilter(Rule(), Switch), [Guid.NewGuid(), _episode.Id, Guid.NewGuid()]);
        Assert.Equal(1, (int)args["startIndex"]!);
        Assert.Equal(3, result.TotalRecordCount);
        Assert.Equal(_episode.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task RealMvcResumeEndpointsFilterAndPaginateWhileNextUpPassesThrough()
    {
        StartBoth();
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(Rule());
        builder.Services.AddSingleton(Switch);
        builder.Services.AddSingleton<ResumeFilter>();
        builder.Services.AddSingleton(new ResumeFixture([_episode.Id, _existingEpisode.Id, Guid.NewGuid()]));
        builder.Services.AddControllers(options => options.Filters.AddService<ResumeFilter>(int.MinValue))
            .AddApplicationPart(typeof(ItemsController).Assembly);
        await using var app = builder.Build();
        app.Use(async (http, next) =>
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _user.Id.ToString())], "fixture"));
            await next();
        });
        app.MapControllers();
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new Uri(address) };
        foreach (var route in new[] { "/test/resume", "/test/resume-legacy" })
        {
            var result = (await client.GetFromJsonAsync<QueryResult<BaseItemDto>>(route + "?startIndex=0&limit=1"))!;
            Assert.Equal(_existingEpisode.Id, Assert.Single(result.Items).Id);
            Assert.Equal(2, result.TotalRecordCount);
        }
        var nextUp = (await client.GetFromJsonAsync<QueryResult<BaseItemDto>>("/test/nextup?startIndex=0&limit=1"))!;
        Assert.Equal(_episode.Id, Assert.Single(nextUp.Items).Id);
        Assert.Equal(3, nextUp.TotalRecordCount);
    }

    [Fact]
    public void RealPlaybackQualifiesAndADuplicateStartDoesNotReset()
    {
        Run(_tracker.OnEvent(Start(_episode)));
        for (var seconds = 10; seconds <= 180; seconds += 10)
        {
            _clock.Seconds += 10;
            Run(_tracker.OnEvent(Progress(seconds)));
            if (seconds == 90) Run(_tracker.OnEvent(Start(_episode)));
        }
        Assert.False(_tracker.ShouldHide(_user.Id, _episode.Id));
    }

    [Fact]
    public void QualificationSurvivesARestartAndABriefLaterTry()
    {
        Qualify(_tracker);
        var restarted = NewTracker();
        Assert.False(restarted.ShouldHide(_user.Id, _episode.Id));
        Run(restarted.OnEvent(Start(_episode, "later")));
        _clock.Seconds += 1;
        Run(restarted.OnEvent(Progress(1500, stream: "later")));
        Run(restarted.OnEvent(Stop(1500, "later")));
        Assert.False(restarted.ShouldHide(_user.Id, _episode.Id));
    }

    [Fact]
    public void ARewatchOfAFinishedTitleMustQualifyAgain()
    {
        Qualify(_tracker);
        _data[_episode.Id].Played = true;
        _data[_episode.Id].PlaybackPositionTicks = 0;
        Run(_tracker.OnEvent(Start(_episode, "rewatch")));
        Assert.True(_tracker.ShouldHide(_user.Id, _episode.Id));
    }

    [Fact]
    public void ALateStopForAPreviousStreamCannotResetTheCurrentAttempt()
    {
        Run(_tracker.OnEvent(Start(_episode, "previous")));
        Run(_tracker.OnEvent(Start(_episode, "current")));
        _clock.Seconds += 90;
        Run(_tracker.OnEvent(Progress(90, stream: "current")));
        Run(_tracker.OnEvent(Stop(1500, "previous")));
        _clock.Seconds += 90;
        Run(_tracker.OnEvent(Progress(180, stream: "current")));
        Assert.False(_tracker.ShouldHide(_user.Id, _episode.Id));
    }

    [Fact]
    public void AManuallyResetProgressStartsAFreshAttempt()
    {
        Qualify(_tracker);
        Run(_tracker.OnEvent(Stop(180)));
        _data[_episode.Id].PlaybackPositionTicks = 0;
        Run(_tracker.OnEvent(Start(_episode, "after-reset")));
        Assert.True(_tracker.ShouldHide(_user.Id, _episode.Id));
    }

    [Theory]
    [InlineData("broken")]
    [InlineData("null")]
    [InlineData("{\"not-a-key\": false}")]
    [InlineData("{\"a/b\": true}")]
    public void AnUnreadableStateFileFailsOpenWithoutBeingOverwritten(string contents)
    {
        var path = Path.Combine(_directory, "broken.json");
        File.WriteAllText(path, contents);
        var store = new QualificationStore(path);
        Assert.False(store.Healthy);
        store.Set(QualificationStore.Key(_user.Id, _episode.Id), false);
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Fact]
    public void AnUnreadableStateFileStillLetsTheTrackerStartAndHidesNothing()
    {
        var path = PlaybackTracker.StatePath(_paths);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "null");
        var tracker = NewTracker();
        Run(tracker.OnEvent(Start(_episode)));
        Assert.False(tracker.ShouldHide(_user.Id, _episode.Id));
    }

    [Fact]
    public void AFailedStateWriteCannotHideItems()
    {
        var blocker = Path.Combine(_directory, "not-a-directory");
        File.WriteAllText(blocker, "blocker");
        var store = new QualificationStore(Path.Combine(blocker, "qualification.json"));
        store.Set(QualificationStore.Key(_user.Id, _episode.Id), false);
        Assert.False(store.Healthy);
    }

    [Fact]
    public void AnAlternateMovieVersionCannotBypassQualification()
    {
        var primary = new Movie { Id = Guid.NewGuid() };
        var alternate = new Movie { Id = Guid.NewGuid(), PrimaryVersionId = primary.Id };
        _data[primary.Id] = new() { Key = primary.Id.ToString("N") };
        _data[alternate.Id] = new() { Key = alternate.Id.ToString("N") };
        BaseItem.LibraryManager = Proxy<ILibraryManager>.Make((method, arguments) => method.Name switch
        {
            "GetLinkedAlternateVersions" => ((BaseItem)arguments![0]!).Id == primary.Id ? new[] { alternate } : Array.Empty<Video>(),
            "GetLocalAlternateVersionIds" => Array.Empty<Guid>(),
            "GetItemById" => primary,
            _ => throw new InvalidOperationException("Unexpected library call: " + method.Name),
        });
        Run(_tracker.OnEvent(new PlaybackStartEventArgs { Item = primary, Users = [_user], Session = _session,
            PlaySessionId = "alternate", MediaSourceId = alternate.Id.ToString("N"), PlaybackPositionTicks = 0 }));
        Assert.True(_tracker.ShouldHide(_user.Id, primary.Id));
        Assert.True(_tracker.ShouldHide(_user.Id, alternate.Id));
        _clock.Seconds += 180;
        Run(_tracker.OnEvent(new PlaybackProgressEventArgs { Item = primary, Users = [_user], Session = _session,
            PlaySessionId = "alternate", MediaSourceId = alternate.Id.ToString("N"), PlaybackPositionTicks = Ticks(180) }));
        Assert.False(_tracker.ShouldHide(_user.Id, primary.Id));
        Assert.False(_tracker.ShouldHide(_user.Id, alternate.Id));
    }

    [Fact]
    public void APausedTabCannotResetAnotherStreamOnTheSameSession()
    {
        var movie = new Movie { Id = Guid.NewGuid() };
        _data[movie.Id] = new() { Key = movie.Id.ToString("N") };
        Run(_tracker.OnEvent(Start(_existingEpisode, "paused-tab")));
        Run(_tracker.OnEvent(Start(movie, "active-tab")));
        for (var seconds = 10; seconds <= 180; seconds += 10)
        {
            _clock.Seconds += 10;
            Run(_tracker.OnEvent(Progress(900, paused: true, stream: "paused-tab", item: _existingEpisode)));
            Run(_tracker.OnEvent(Progress(seconds, stream: "active-tab", item: movie)));
        }
        Assert.False(_tracker.ShouldHide(_user.Id, movie.Id));
        Run(_tracker.OnEvent(new PlaybackStopEventArgs { Item = _existingEpisode, Users = [_user], Session = _session,
            PlaySessionId = "paused-tab", PlaybackPositionTicks = Ticks(900) }));
        Assert.False(_tracker.ShouldHide(_user.Id, movie.Id));
    }

    [Fact]
    public void TheNextEpisodeOfAShowBeingWatchedJoinsAtOnce()
    {
        var show = Guid.NewGuid();
        var finished = EpisodeOf(show);
        var next = EpisodeOf(show);
        Try(finished, 300);
        _played.Add((_user.Id, finished.Id));
        Try(next, 30);
        Assert.True(_tracker.ShouldHide(_user.Id, next.Id), "still pending by the three-minute guard");
        Assert.Empty(Rule().Hidden(_user.Id, [Row(next)]));
    }

    [Fact]
    public void AnEpisodeThatQualifiedWithoutBeingFinishedAlsoCounts()
    {
        var show = Guid.NewGuid();
        var earlier = EpisodeOf(show);
        var later = EpisodeOf(show);
        Try(earlier, 200);
        Try(later, 30);
        Assert.Empty(Rule().Hidden(_user.Id, [Row(later)]));
        Assert.Empty(Rule().Hidden(_user.Id, [Row(earlier), Row(later)]));
    }

    [Fact]
    public void AnAnswerIsRememberedUntilTheUsersDataChanges()
    {
        var show = Guid.NewGuid();
        var finished = EpisodeOf(show);
        var next = EpisodeOf(show);
        Try(next, 30);
        Assert.Equal(new HashSet<Guid> { next.Id }, Rule().Hidden(_user.Id, [Row(next)]));
        var asked = _lookups;
        Assert.InRange(asked, 1, 2);
        Rule().Hidden(_user.Id, [Row(next)]);
        Assert.Equal(asked, _lookups); // an abandoned try costs nothing on the next loads

        _played.Add((_user.Id, finished.Id));
        _saved!(null, new UserDataSaveEventArgs { UserId = _otherUser.Id, Item = finished, UserData = new() { Key = "k" } });
        Assert.Equal(new HashSet<Guid> { next.Id }, Rule().Hidden(_user.Id, [Row(next)])); // another user's change
        _saved!(null, new UserDataSaveEventArgs { UserId = _user.Id, Item = finished, UserData = new() { Key = "k" } });
        Assert.Empty(Rule().Hidden(_user.Id, [Row(next)]));
    }

    [Fact]
    public void ANewShowAndAMovieStillNeedThreeMinutes()
    {
        var first = EpisodeOf(Guid.NewGuid());
        var movie = new Movie { Id = Guid.NewGuid() };
        _data[movie.Id] = new() { Key = movie.Id.ToString("N") };
        Try(first, 30);
        Try(movie, 30);
        Assert.Equal(new HashSet<Guid> { first.Id, movie.Id }, Rule().Hidden(_user.Id, [Row(first), Row(movie)]));
    }

    [Fact]
    public void AnotherUsersHistoryDoesNotCount()
    {
        var show = Guid.NewGuid();
        var theirs = EpisodeOf(show);
        var qualified = EpisodeOf(show);
        var mine = EpisodeOf(show);
        _played.Add((_otherUser.Id, theirs.Id));
        Try(qualified, 200, _otherUser);
        Try(mine, 30);
        Assert.Equal(new HashSet<Guid> { mine.Id }, Rule().Hidden(_user.Id, [Row(mine)]));
    }

    [Fact]
    public void ReplayingTheOnlyEpisodePlayedIsStillACheckedTry()
    {
        var only = EpisodeOf(Guid.NewGuid());
        _played.Add((_user.Id, only.Id));
        Try(only, 30);
        Assert.Equal(new HashSet<Guid> { only.Id }, Rule().Hidden(_user.Id, [Row(only)]));
    }

    [Fact]
    public void AShowOnlyTriedIsHeldFromNextUpUntilAnEpisodeCounts()
    {
        var (tried, watched, untouched) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        EpisodeOf(tried);
        var late = EpisodeOf(tried);
        var finished = EpisodeOf(watched);
        var next = EpisodeOf(watched);
        _played.Add((_user.Id, finished.Id));
        Assert.Empty(Rule().HeldShows(_user.Id, [tried, watched, untouched]));
        Try(late, 30);
        Try(next, 30);
        Assert.Equal(new HashSet<Guid> { tried }, Rule().HeldShows(_user.Id, [tried, watched, untouched]));
        Assert.Empty(Rule().HeldShows(_user.Id, [watched]));
        Assert.Empty(Rule().HeldShows(_otherUser.Id, [tried]));

        // Skipping to the end marks the episode played: the one after it is a real next up.
        _played.Add((_user.Id, late.Id));
        Assert.Empty(Rule().HeldShows(_user.Id, [tried]));
        _played.Remove((_user.Id, late.Id));
        Try(late, 200);
        Assert.Empty(Rule().HeldShows(_user.Id, [tried]));
    }

    [Fact]
    public void TheNextUpRouteLeavesOutAShowOnlyTriedExceptOnItsOwnPage()
    {
        var (tried, other) = (Guid.NewGuid(), Guid.NewGuid());
        var first = EpisodeOf(tried);
        Try(EpisodeOf(tried), 30);
        var next = EpisodeOf(other);
        Assert.Equal([next.Id], NextUp(null).Items.Select(item => item.Id));
        Assert.Equal(1, NextUp(null).TotalRecordCount);
        Assert.Equal([first.Id, next.Id], NextUp(tried).Items.Select(item => item.Id));
        Assert.Equal([first.Id, next.Id], NextUp(null, "GetUpcomingEpisodes").Items.Select(item => item.Id));
        _enabled = false;
        Assert.Equal([first.Id, next.Id], NextUp(null).Items.Select(item => item.Id));

        QueryResult<BaseItemDto> NextUp(Guid? seriesId, string route = "GetNextUp")
        {
            var http = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _user.Id.ToString())], "test")),
            };
            var action = new ActionContext(http, new RouteData(), new ControllerActionDescriptor
                { ControllerName = "TvShows", ActionName = route }, new ModelStateDictionary());
            var executed = new ActionExecutedContext(action, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 2,
                    new[] { first, next }.Select(episode => new BaseItemDto { Id = episode.Id, SeriesId = episode.SeriesId }).ToArray())),
            };
            var arguments = new Dictionary<string, object?> { ["seriesId"] = seriesId };
            Run(new NextUpFilter(Rule(), Switch).OnActionExecutionAsync(new ActionExecutingContext(action, [], arguments, new object()), () => Task.FromResult(executed)));
            return (QueryResult<BaseItemDto>)((ObjectResult)executed.Result!).Value!;
        }
    }

    [Fact]
    public void TheResumeRouteLetsTheNextEpisodeIn()
    {
        var show = Guid.NewGuid();
        var finished = EpisodeOf(show);
        var next = EpisodeOf(show);
        Try(finished, 300);
        _played.Add((_user.Id, finished.Id));
        Try(next, 30);
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _user.Id.ToString())], "test")),
        };
        var action = new ActionContext(http, new RouteData(), new ControllerActionDescriptor
            { ControllerName = "Items", ActionName = "GetResumeItems" }, new ModelStateDictionary());
        var executing = new ActionExecutingContext(action, [], new Dictionary<string, object?> { ["userId"] = _user.Id }, new object());
        ActionExecutedContext? executed = null;
        Run(new ResumeFilter(Rule(), Switch).OnActionExecutionAsync(executing, () =>
        {
            executed = new ActionExecutedContext(action, [], new object())
            {
                Result = new ObjectResult(new QueryResult<BaseItemDto>(0, 1,
                    [new BaseItemDto { Id = next.Id, Type = BaseItemKind.Episode, SeriesId = show }])),
            };
            return Task.FromResult(executed);
        }));
        Assert.Equal(next.Id, Assert.Single(((QueryResult<BaseItemDto>)((ObjectResult)executed!.Result!).Value!).Items).Id);
    }

    /// <summary>Runs the filter around a simulated Resume action for the user, asking for row 1 with a limit of 1.</summary>
    private (Dictionary<string, object?> Args, QueryResult<BaseItemDto> Result) RunFilter(ResumeFilter filter, Guid[] rows)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("Jellyfin-UserId", _user.Id.ToString())], "test")),
        };
        var action = new ActionContext(http, new RouteData(), new ControllerActionDescriptor
            { ControllerName = "Items", ActionName = "GetResumeItems" }, new ModelStateDictionary());
        var args = new Dictionary<string, object?> { ["userId"] = _user.Id, ["startIndex"] = 1, ["limit"] = 1 };
        var executing = new ActionExecutingContext(action, [], args, new object());
        var seen = new Dictionary<string, object?>();
        ActionExecutedContext? executed = null;
        Run(filter.OnActionExecutionAsync(executing, () =>
        {
            foreach (var (key, value) in args) seen[key] = value;
            var start = (int)args["startIndex"]!;
            var limit = args["limit"] as int?;
            var page = rows.Skip(start).Take(limit ?? int.MaxValue).Select(id => new BaseItemDto { Id = id }).ToArray();
            executed = new ActionExecutedContext(action, [], new object())
                { Result = new ObjectResult(new QueryResult<BaseItemDto>(start, rows.Length, page)) };
            return Task.FromResult(executed);
        }));
        return (seen, (QueryResult<BaseItemDto>)((ObjectResult)executed!.Result!).Value!);
    }
}
