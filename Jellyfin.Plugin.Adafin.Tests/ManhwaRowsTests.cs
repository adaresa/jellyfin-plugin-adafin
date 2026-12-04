using System.Security.Claims;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Adafin.Manhwa;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Adafin.Tests;

/// <summary>Manhwa in Jellyfin's home rows: one chapter per series in Continue Reading, series in Recently Added.</summary>
public sealed class ManhwaRowsTests
{
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Manhwa = Guid.NewGuid();

    private static BaseItemDto Item(Guid id, int minutesAgo) =>
        new() { Id = id, UserData = new UserItemDataDto { Key = id.ToString("N"), ItemId = id, LastPlayedDate = DateTime.UtcNow.AddMinutes(-minutesAgo) } };

    private static BaseItemDto Episode(Guid show, int minutesAgo)
    {
        var item = Item(Guid.NewGuid(), minutesAgo);
        item.Type = BaseItemKind.Episode;
        item.SeriesId = show;
        return item;
    }

    private static IReadOnlyList<BaseItemDto> Group(
        IReadOnlyList<BaseItemDto> items, Dictionary<Guid, Guid> manhwa,
        Func<Guid, IReadOnlyList<BaseItemDto>, (BaseItemDto, DateTime?)?>? next = null, bool shows = true) =>
        ManhwaRows.OnePerTitle(
            items,
            item => shows && item.Type == BaseItemKind.Episode ? item.SeriesId : null,
            item => manhwa.TryGetValue(item.Id, out var series) ? series : null,
            groups => groups
                .Select(group => (group.Key, Card: (next ?? ((_, _) => null))(group.Key, group.Value)))
                .Where(found => found.Card is not null)
                .ToDictionary(found => found.Key, found => found.Card!.Value));

    [Fact]
    public void Continue_Watching_keeps_the_episode_played_last_of_each_show_and_every_movie()
    {
        var (show, other) = (Guid.NewGuid(), Guid.NewGuid());
        var movie = Item(Guid.NewGuid(), 1);
        var e5 = Episode(show, 2);
        var x1 = Episode(other, 3);
        var e4 = Episode(show, 4);
        var movie2 = Item(Guid.NewGuid(), 5);
        Assert.Equal([movie.Id, e5.Id, x1.Id, movie2.Id], Group([movie, e5, x1, e4, movie2], []).Select(item => item.Id));
        // Off: Jellyfin's row.
        Assert.Equal(5, Group([movie, e5, x1, e4, movie2], [], shows: false).Count);
    }

    [Fact]
    public void Continue_Reading_shows_where_a_series_continues_at_the_time_it_was_last_read()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var movie = Item(Guid.NewGuid(), 10);
        var a1 = Item(Guid.NewGuid(), 600); // a chapter left long ago
        var b1 = Item(Guid.NewGuid(), 20);
        var b2 = Item(Guid.NewGuid(), 30);
        var manhwa = new Dictionary<Guid, Guid> { [a1.Id] = a, [b1.Id] = b, [b2.Id] = b };
        // Series a: chapter 9 was finished a minute ago, so it continues at chapter 10, not in Jellyfin's row.
        var a10 = Item(Guid.NewGuid(), 0);
        a10.UserData = null;
        var asked = new List<(Guid, int)>();
        var row = Group([movie, b1, b2, a1], manhwa, (series, entries) =>
        {
            asked.Add((series, entries.Count));
            return series == a ? (a10, DateTime.UtcNow.AddMinutes(-1)) : (b2, b1.UserData!.LastPlayedDate);
        });
        Assert.Equal([a10.Id, movie.Id, b2.Id], row.Select(item => item.Id));
        Assert.Equal([(b, 2), (a, 1)], asked);
    }

    [Fact]
    public void A_series_without_a_place_to_continue_keeps_its_chapter_read_last_and_no_times_no_reordering()
    {
        var a = Guid.NewGuid();
        var a2 = Item(Guid.NewGuid(), 5);
        var a3 = Item(Guid.NewGuid(), 3);
        var movie = Item(Guid.NewGuid(), 4);
        var manhwa = new Dictionary<Guid, Guid> { [a2.Id] = a, [a3.Id] = a };
        Assert.Equal([a3.Id, movie.Id], Group([a2, movie, a3], manhwa).Select(item => item.Id));

        // Without user data (enableUserData=false) Jellyfin's order stays.
        var plain = new[] { new BaseItemDto { Id = Guid.NewGuid() }, new BaseItemDto { Id = Guid.NewGuid() } };
        Assert.Equal(plain.Select(item => item.Id), Group(plain, []).Select(item => item.Id));
    }

    [Fact]
    public void The_continue_watching_rule_runs_inside_this_filter()
    {
        // Outer filters have the lower order: the rule drops what doesn't qualify, then one card per title is kept.
        Assert.True(ManhwaRowsFilter.FilterOrder < Jellyfin.Plugin.Adafin.ContinueWatching.ResumeFilter.FilterOrder);
    }

    [Fact]
    public async Task Shows_alone_group_Resume_and_leave_Latest_to_Jellyfin()
    {
        var rows = new FakeRows { Enabled = false, ShowsBySeries = true, Latest = [new BaseItemDto()] };
        var show = Guid.NewGuid();
        var items = new[] { Episode(show, 1), Episode(show, 2), Item(Guid.NewGuid(), 3) };
        rows.Series[items[2].Id] = Guid.NewGuid();
        var run = await Resume(rows, items, start: 0, limit: 10);
        Assert.Equal([items[0].Id, items[2].Id], run.Result.Items.Select(item => item.Id));
        var latest = await Latest(rows, new() { ["userId"] = User, ["parentId"] = Manhwa, ["limit"] = 16 });
        Assert.True(latest.Next);
    }

    [Fact]
    public async Task Resume_puts_the_chapter_where_the_series_continues()
    {
        var rows = new FakeRows();
        var a = Guid.NewGuid();
        var items = new[] { Item(Guid.NewGuid(), 1), Item(Guid.NewGuid(), 2) };
        rows.Series[items[0].Id] = rows.Series[items[1].Id] = a;
        var next = new BaseItemDto { Id = Guid.NewGuid() };
        rows.Next[a] = new ManhwaContinue(next.Id, DateTime.UtcNow);
        rows.Items[next.Id] = next;
        var run = await Resume(rows, items, start: 0, limit: 10);
        Assert.Equal([next.Id], run.Result.Items.Select(item => item.Id));
        Assert.Equal(2, rows.Lookups);

        // A place in the row is used as it is.
        rows.Next[a] = new ManhwaContinue(items[1].Id, DateTime.UtcNow);
        run = await Resume(rows, items, start: 0, limit: 10);
        Assert.Same(items[1], Assert.Single(run.Result.Items));
    }

    [Fact]
    public async Task Every_series_of_the_row_is_looked_up_together()
    {
        var rows = new FakeRows();
        var items = Enumerable.Range(1, 6).Select(minutes => Item(Guid.NewGuid(), minutes)).ToArray();
        var series = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        for (var i = 0; i < items.Length; i++) rows.Series[items[i].Id] = series[i % 3];
        foreach (var each in series)
        {
            var next = new BaseItemDto { Id = Guid.NewGuid() };
            rows.Next[each] = new ManhwaContinue(next.Id, DateTime.UtcNow);
            rows.Items[next.Id] = next;
        }
        var run = await Resume(rows, items, start: 0, limit: 10);
        Assert.Equal(3, run.Result.Items.Count);
        Assert.Equal(2, rows.Lookups); // where they continue, then the cards not in the row
    }

    [Fact]
    public void Recently_Added_lists_each_series_once_newest_first_up_to_the_limit()
    {
        var (a, b, c, d) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var seen = new HashSet<Guid>();
        Assert.Equal([a, b], ManhwaRows.NewestSeries([a, a, b, a], 3, seen));
        // The next batch of chapters: series already listed are skipped.
        Assert.Equal([c], ManhwaRows.NewestSeries([b, c, a, d], 1, seen));
        Assert.Empty(ManhwaRows.NewestSeries([d], 0, seen));
    }

    [Fact]
    public void Recently_Added_stops_reading_chapters_at_the_cap()
    {
        // One series with a long unread backlog, as when the user hides played chapters: never enough series.
        var series = Guid.NewGuid();
        var starts = new List<int>();
        var found = ManhwaRows.GatherSeries(start =>
        {
            starts.Add(start);
            return (Enumerable.Repeat(series, ManhwaRows.Batch).ToArray(), ManhwaRows.Batch);
        }, 16);
        Assert.Equal([series], found);
        Assert.Equal(ManhwaRows.MaxChapters, starts.Count * ManhwaRows.Batch);

        // A short library ends the walk at its end; enough series end it at once.
        starts.Clear();
        ManhwaRows.GatherSeries(start => { starts.Add(start); return ([series], 1); }, 16);
        Assert.Equal([0], starts);
        starts.Clear();
        ManhwaRows.GatherSeries(start =>
        {
            starts.Add(start);
            return (Enumerable.Range(0, ManhwaRows.Batch).Select(_ => Guid.NewGuid()).ToArray(), ManhwaRows.Batch);
        }, 16);
        Assert.Equal([0], starts);
    }

    [Fact]
    public void Options_follow_the_query_as_Jellyfin_builds_them()
    {
        var options = ManhwaRowsFilter.Options(new Dictionary<string, object?>
        {
            ["fields"] = new[] { ItemFields.PrimaryImageAspectRatio },
            ["enableImages"] = null,
            ["imageTypeLimit"] = 1,
            ["enableUserData"] = false,
            ["enableImageTypes"] = new[] { ImageType.Primary, ImageType.Thumb },
        });
        Assert.Equal([ItemFields.PrimaryImageAspectRatio], options.Fields);
        Assert.True(options.EnableImages);
        Assert.Equal(1, options.ImageTypeLimit);
        Assert.False(options.EnableUserData);
        Assert.Equal([ImageType.Primary, ImageType.Thumb], options.ImageTypes);
    }

    [Fact]
    public async Task Resume_is_asked_whole_grouped_then_paged()
    {
        var rows = new FakeRows();
        var a = Guid.NewGuid();
        var items = new[] { Item(Guid.NewGuid(), 1), Item(Guid.NewGuid(), 2), Item(Guid.NewGuid(), 3), Item(Guid.NewGuid(), 4) };
        rows.Series[items[1].Id] = a;
        rows.Series[items[2].Id] = a;
        var run = await Resume(rows, items, start: 1, limit: 1);
        Assert.Equal(0, run.Seen["startIndex"]);
        Assert.Null(run.Seen["limit"]);
        Assert.Equal(3, run.Result.TotalRecordCount);
        Assert.Equal(1, run.Result.StartIndex);
        Assert.Equal(items[1].Id, Assert.Single(run.Result.Items).Id);
    }

    [Fact]
    public async Task Resume_is_Jellyfins_when_off_and_paged_as_asked_when_grouping_fails()
    {
        var items = new[] { Item(Guid.NewGuid(), 1), Item(Guid.NewGuid(), 2), Item(Guid.NewGuid(), 3) };
        var off = await Resume(new FakeRows { Enabled = false }, items, start: 1, limit: 1);
        Assert.Equal(1, off.Seen["startIndex"]);
        Assert.Same(off.Original, off.Result);

        var failing = await Resume(new FakeRows { Throws = true }, items, start: 1, limit: 1);
        Assert.Equal(3, failing.Result.TotalRecordCount);
        Assert.Equal(items[1].Id, Assert.Single(failing.Result.Items).Id);
    }

    [Fact]
    public async Task Latest_of_a_manhwa_library_is_its_series_without_asking_Jellyfin()
    {
        var series = new BaseItemDto { Id = Guid.NewGuid(), Name = "Series" };
        var rows = new FakeRows { Latest = [series] };
        var run = await Latest(rows, new() { ["userId"] = null, ["parentId"] = Manhwa, ["limit"] = 16, ["includeItemTypes"] = Array.Empty<BaseItemKind>() });
        Assert.False(run.Next);
        Assert.Equal((User, Manhwa, 16), rows.Asked);
        Assert.Equal([series], Assert.IsAssignableFrom<IEnumerable<BaseItemDto>>(Assert.IsType<OkObjectResult>(run.Result).Value));
    }

    [Theory]
    [InlineData("no parent")]
    [InlineData("movies only")]
    [InlineData("not a manhwa library")]
    [InlineData("failing")]
    [InlineData("off")]
    public async Task Latest_is_Jellyfins_otherwise(string why)
    {
        var rows = new FakeRows { Latest = [new BaseItemDto()] };
        var args = new Dictionary<string, object?> { ["userId"] = User, ["parentId"] = Manhwa, ["limit"] = 16 };
        switch (why)
        {
        case "no parent": args["parentId"] = null; break;
        case "movies only": args["includeItemTypes"] = new[] { BaseItemKind.Movie }; break;
        case "not a manhwa library": rows.Latest = null; break;
        case "failing": rows.Throws = true; break;
        case "off": rows.Enabled = false; break;
        }
        var run = await Latest(rows, args);
        Assert.True(run.Next);
        Assert.Null(run.Result);
    }

    [Fact]
    public async Task Another_users_rows_are_Jellyfins_unless_an_administrator_asks()
    {
        var other = Guid.NewGuid();
        var rows = new FakeRows { Latest = [new BaseItemDto()] };
        var args = new Dictionary<string, object?> { ["userId"] = other, ["parentId"] = Manhwa, ["limit"] = 16 };
        var run = await Latest(rows, args);
        Assert.True(run.Next, "Jellyfin's action decides, and refuses a non-administrator");
        Assert.Null(rows.Asked);

        run = await Latest(rows, new(args), administrator: true);
        Assert.False(run.Next);
        Assert.Equal((other, Manhwa, 16), rows.Asked);

        // Their own user ID, given explicitly, is fine.
        run = await Latest(rows, new(args) { ["userId"] = User });
        Assert.False(run.Next);
        Assert.Equal((User, Manhwa, 16), rows.Asked);
    }

    [Fact]
    public async Task Another_users_Resume_is_left_as_Jellyfin_answers()
    {
        var rows = new FakeRows();
        var items = new[] { Item(Guid.NewGuid(), 1), Item(Guid.NewGuid(), 2), Item(Guid.NewGuid(), 3) };
        rows.Series[items[0].Id] = rows.Series[items[1].Id] = Guid.NewGuid();
        var run = await Resume(rows, items, start: 1, limit: 1, userId: Guid.NewGuid());
        Assert.Equal(1, run.Seen["startIndex"]);
        Assert.Same(run.Original, run.Result);

        var mine = await Resume(rows, items, start: 0, limit: 5, userId: User);
        Assert.Equal(2, mine.Result.TotalRecordCount);
    }

    [Fact]
    public async Task Other_routes_pass_untouched()
    {
        var rows = new FakeRows { Throws = true };
        var (context, _) = Context("Items", "GetItems", new() { ["startIndex"] = 3, ["limit"] = 2 });
        var ran = false;
        await new ManhwaRowsFilter(rows, NullLogger<ManhwaRowsFilter>.Instance).OnActionExecutionAsync(context, () =>
        {
            ran = true;
            return Task.FromResult(new ActionExecutedContext(context, [], new object()));
        });
        Assert.True(ran);
        Assert.Equal(3, context.ActionArguments["startIndex"]);
        Assert.Equal(2, context.ActionArguments["limit"]);
    }

    private static (ActionExecutingContext Context, ActionContext Action) Context(
        string controller, string action, Dictionary<string, object?> args, bool administrator = false)
    {
        // As Jellyfin's authentication handler sets them.
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("Jellyfin-UserId", User.ToString()), new Claim(ClaimTypes.Role, administrator ? "Administrator" : "User")], "test")),
        };
        var context = new ActionContext(http, new RouteData(), new ControllerActionDescriptor
            { ControllerName = controller, ActionName = action }, new ModelStateDictionary());
        return (new ActionExecutingContext(context, [], args, new object()), context);
    }

    private sealed record ResumeRun(Dictionary<string, object?> Seen, QueryResult<BaseItemDto> Original, QueryResult<BaseItemDto> Result);

    /// <summary>A Resume call for rows <paramref name="items"/>, Jellyfin paging what it is asked for.</summary>
    private static async Task<ResumeRun> Resume(FakeRows rows, BaseItemDto[] items, int start, int limit, Guid? userId = null)
    {
        var (context, action) = Context("Items", "GetResumeItemsLegacy", new() { ["userId"] = userId ?? User, ["startIndex"] = start, ["limit"] = limit });
        var seen = new Dictionary<string, object?>();
        QueryResult<BaseItemDto>? original = null;
        ActionExecutedContext? executed = null;
        await new ManhwaRowsFilter(rows, NullLogger<ManhwaRowsFilter>.Instance).OnActionExecutionAsync(context, () =>
        {
            foreach (var (key, value) in context.ActionArguments) seen[key] = value;
            var from = (int)context.ActionArguments["startIndex"]!;
            var take = context.ActionArguments["limit"] as int?;
            original = new QueryResult<BaseItemDto>(from, items.Length, items.Skip(from).Take(take ?? int.MaxValue).ToArray());
            executed = new ActionExecutedContext(action, [], new object()) { Result = new ObjectResult(original) };
            return Task.FromResult(executed);
        });
        return new ResumeRun(seen, original!, (QueryResult<BaseItemDto>)((ObjectResult)executed!.Result!).Value!);
    }

    private static async Task<(bool Next, IActionResult? Result)> Latest(FakeRows rows, Dictionary<string, object?> args, bool administrator = false)
    {
        var (context, action) = Context("UserLibrary", "GetLatestMedia", args, administrator);
        var next = false;
        await new ManhwaRowsFilter(rows, NullLogger<ManhwaRowsFilter>.Instance).OnActionExecutionAsync(context, () =>
        {
            next = true;
            return Task.FromResult(new ActionExecutedContext(action, [], new object()));
        });
        return (next, context.Result);
    }

    private sealed class FakeRows : IManhwaRows
    {
        public bool Enabled { get; set; } = true;

        public bool ShowsBySeries { get; set; }

        public bool Throws { get; set; }

        public Dictionary<Guid, ManhwaContinue> Next { get; } = [];

        public Dictionary<Guid, BaseItemDto> Items { get; } = [];

        public int Lookups { get; private set; }

        public IReadOnlyDictionary<Guid, ManhwaContinue> Continue(Guid userId, IReadOnlyCollection<Guid> seriesIds)
        {
            Lookups++;
            return seriesIds.Where(Next.ContainsKey).ToDictionary(series => series, series => Next[series]);
        }

        IReadOnlyList<BaseItemDto> IManhwaRows.Items(Guid userId, IReadOnlyCollection<Guid> chapterIds, DtoOptions options)
        {
            Lookups++;
            return chapterIds.Where(Items.ContainsKey).Select(id => Items[id]).ToArray();
        }

        public Dictionary<Guid, Guid> Series { get; } = [];

        public IReadOnlyList<BaseItemDto>? Latest { get; set; }

        public (Guid User, Guid Parent, int Limit)? Asked { get; private set; }

        public Guid? SeriesOf(Guid itemId) =>
            Throws ? throw new InvalidOperationException("broken") : Series.TryGetValue(itemId, out var series) ? series : null;

        IReadOnlyList<BaseItemDto>? IManhwaRows.Latest(Guid userId, Guid parentId, int limit, bool? isPlayed, DtoOptions options)
        {
            if (Throws) throw new InvalidOperationException("broken");
            Asked = (userId, parentId, limit);
            return Latest;
        }
    }
}
