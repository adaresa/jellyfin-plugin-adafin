using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Manhwa;

/// <summary>
/// <see cref="IManhwaRows"/> on Jellyfin's Resume and Latest routes, for every client of the server (Jellyfin web,
/// the apps, other players): one card per manhwa series and per show in Resume, series in a manhwa library's Latest.
/// Any failure leaves Jellyfin's own answer.
/// </summary>
public sealed class ManhwaRowsFilter(IManhwaRows rows, ILogger<ManhwaRowsFilter> logger) : IAsyncActionFilter, IOrderedFilter
{
    /// <summary>
    /// Outside every other Resume filter, the Continue Watching rule's included (<see cref="ContinueWatching.ResumeFilter"/>,
    /// one inside): that rule first drops what doesn't qualify yet, then this one keeps one card per title. The
    /// other way round, a show's newest episode, not yet qualified, would take its card and then be dropped,
    /// leaving the show out altogether. This one pages the row.
    /// </summary>
    public const int FilterOrder = int.MinValue;

    /// <summary>Jellyfin's role claim for administrators (Jellyfin.Api's <c>UserRoles.Administrator</c>).</summary>
    private const string AdministratorRole = "Administrator";

    public int Order => FilterOrder;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!(rows.Enabled || rows.ShowsBySeries) || context.ActionDescriptor is not ControllerActionDescriptor descriptor
            || Caller(context) is not { } user)
        {
            await next();
            return;
        }
        switch ((descriptor.ControllerName, descriptor.ActionName))
        {
        case ("Items", "GetResumeItems" or "GetResumeItemsLegacy"):
            await Resume(context, next, user);
            return;
        case ("UserLibrary", "GetLatestMedia" or "GetLatestMediaLegacy"):
            if (!rows.Enabled || !Latest(context, user)) await next();
            return;
        default:
            await next();
            return;
        }
    }

    /// <summary>Asks Jellyfin for the whole row, keeps one card per title, then takes the page asked for.</summary>
    private async Task Resume(ActionExecutingContext context, ActionExecutionDelegate next, Guid user)
    {
        var arguments = context.ActionArguments;
        arguments.TryGetValue("startIndex", out var requestedStart);
        arguments.TryGetValue("limit", out var requestedLimit);
        var start = requestedStart as int? ?? 0;
        var limit = requestedLimit as int?;
        if (arguments.ContainsKey("startIndex")) arguments["startIndex"] = 0;
        if (arguments.ContainsKey("limit")) arguments["limit"] = null;
        var executed = await next();
        if (executed.Exception is not null || executed.Result is not ObjectResult result
            || result.Value is not QueryResult<BaseItemDto> query) return;
        IReadOnlyList<BaseItemDto> items = query.Items;
        try
        {
            var shows = rows.ShowsBySeries;
            var manhwa = rows.Enabled;
            var options = Options(arguments);
            items = ManhwaRows.OnePerTitle(
                items,
                item => shows && item.Type == BaseItemKind.Episode && item.SeriesId is { } series && series != Guid.Empty ? series : null,
                item => manhwa ? rows.SeriesOf(item.Id) : null,
                (series, entries) => rows.Continue(user, series) is { } next
                    && (entries.FirstOrDefault(entry => entry.Id == next.ChapterId) ?? rows.Item(user, next.ChapterId, options)) is { } card
                        ? (card, next.ReadAt)
                        : null);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not keep one card per title in Continue Watching; Jellyfin's row is shown");
        }
        IEnumerable<BaseItemDto> page = items.Skip(Math.Max(0, start));
        if (limit.HasValue) page = page.Take(Math.Max(0, limit.Value));
        result.Value = new QueryResult<BaseItemDto>(start, items.Count, page.ToArray());
    }

    /// <summary>
    /// The user the request is for, as Jellyfin's <c>RequestHelpers.GetUserId</c> decides it: the signed-in user,
    /// or the <c>userId</c> asked for when that is the same user or the caller is an administrator. Null otherwise
    /// (another user's row asked for by a non-administrator, or no user): then the filter stays out of the way and
    /// Jellyfin's action gives its own answer, a refusal included.
    /// </summary>
    public static Guid? Caller(ActionExecutingContext context)
    {
        var principal = context.HttpContext.User;
        var signedIn = Guid.TryParse(principal.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;
        if (Argument<Guid?>(context.ActionArguments, "userId") is not { } requested || requested == Guid.Empty)
            return signedIn == Guid.Empty ? null : signedIn;
        return requested == signedIn || principal.IsInRole(AdministratorRole) ? requested : null;
    }

    /// <summary>Answers Recently Added for a manhwa library with its series. False: Jellyfin answers.</summary>
    private bool Latest(ActionExecutingContext context, Guid user)
    {
        var arguments = context.ActionArguments;
        if (Argument<Guid?>(arguments, "parentId") is not { } parentId || parentId == Guid.Empty) return false;
        var types = Argument<BaseItemKind[]>(arguments, "includeItemTypes") ?? [];
        if (types.Length > 0 && !types.Contains(BaseItemKind.Book) && !types.Contains(BaseItemKind.Folder)) return false;
        try
        {
            var latest = rows.Latest(user, parentId, Argument<int?>(arguments, "limit") ?? 20, Argument<bool?>(arguments, "isPlayed"), Options(arguments));
            if (latest is null) return false;
            context.Result = new OkObjectResult(latest.AsEnumerable());
            return true;
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not list manhwa series in Recently Added; Jellyfin's row is shown");
            return false;
        }
    }

    /// <summary>The DTO options Jellyfin builds from the same query.</summary>
    public static DtoOptions Options(IDictionary<string, object?> arguments)
    {
        var options = new DtoOptions { Fields = Argument<ItemFields[]>(arguments, "fields") ?? [] };
        options.EnableImages = Argument<bool?>(arguments, "enableImages") ?? true;
        if (Argument<int?>(arguments, "imageTypeLimit") is { } imageTypeLimit) options.ImageTypeLimit = imageTypeLimit;
        if (Argument<bool?>(arguments, "enableUserData") is { } enableUserData) options.EnableUserData = enableUserData;
        if (Argument<ImageType[]>(arguments, "enableImageTypes") is { Length: > 0 } imageTypes) options.ImageTypes = imageTypes;
        return options;
    }

    private static T? Argument<T>(IDictionary<string, object?> arguments, string name) =>
        arguments.TryGetValue(name, out var value) && value is T typed ? typed : default;
}
