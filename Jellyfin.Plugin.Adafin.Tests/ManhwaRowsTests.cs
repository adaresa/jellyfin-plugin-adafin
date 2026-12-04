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

    [Fact]
    public void Continue_Reading_keeps_the_chapter_read_last_of_each_series_in_its_place()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        var movie = Item(Guid.NewGuid(), 1);
        var a3 = Item(Guid.NewGuid(), 2);
        var b1 = Item(Guid.NewGuid(), 30);
        var a2 = Item(Guid.NewGuid(), 60);
        var b2 = Item(Guid.NewGuid(), 5); // read after b1, though Jellyfin's order put it later
        var series = new Dictionary<Guid, Guid> { [a3.Id] = a, [a2.Id] = a, [b1.Id] = b, [b2.Id] = b };
        var kept = ManhwaRows.LatestPerSeries([movie, a3, b1, a2, b2], item => series.TryGetValue(item.Id, out var s) ? s : null);
        Assert.Equal([movie.Id, a3.Id, b2.Id], kept.Select(item => item.Id));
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

        public bool Throws { get; set; }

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
