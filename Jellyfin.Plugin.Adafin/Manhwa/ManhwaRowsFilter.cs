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
/// the apps, other players). Any failure leaves Jellyfin's own answer.
/// </summary>
public sealed class ManhwaRowsFilter(IManhwaRows rows, ILogger<ManhwaRowsFilter> logger) : IAsyncActionFilter, IOrderedFilter
{
    /// <summary>Just inside the Continue Watching filter: it pages what this one leaves, as Jellyfin would.</summary>
    public const int FilterOrder = int.MinValue + 1;

    public int Order => FilterOrder;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!rows.Enabled || context.ActionDescriptor is not ControllerActionDescriptor descriptor)
        {
            await next();
            return;
        }
        switch ((descriptor.ControllerName, descriptor.ActionName))
        {
        case ("Items", "GetResumeItems" or "GetResumeItemsLegacy"):
            await Resume(context, next);
            return;
        case ("UserLibrary", "GetLatestMedia" or "GetLatestMediaLegacy"):
            if (!Latest(context)) await next();
            return;
        default:
            await next();
            return;
        }
    }

    /// <summary>Asks Jellyfin for the whole row, keeps the chapter read last per series, then takes the page asked for.</summary>
    private async Task Resume(ActionExecutingContext context, ActionExecutionDelegate next)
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
            items = ManhwaRows.LatestPerSeries(items, item => rows.SeriesOf(item.Id));
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not group manhwa in Continue Reading; Jellyfin's row is shown");
        }
        IEnumerable<BaseItemDto> page = items.Skip(Math.Max(0, start));
        if (limit.HasValue) page = page.Take(Math.Max(0, limit.Value));
        result.Value = new QueryResult<BaseItemDto>(start, items.Count, page.ToArray());
    }

    /// <summary>Answers Recently Added for a manhwa library with its series. False: Jellyfin answers.</summary>
    private bool Latest(ActionExecutingContext context)
    {
        var arguments = context.ActionArguments;
        if (Argument<Guid?>(arguments, "parentId") is not { } parentId || parentId == Guid.Empty) return false;
        var types = Argument<BaseItemKind[]>(arguments, "includeItemTypes") ?? [];
        if (types.Length > 0 && !types.Contains(BaseItemKind.Book) && !types.Contains(BaseItemKind.Folder)) return false;
        var user = Argument<Guid?>(arguments, "userId") is { } requested && requested != Guid.Empty ? requested
            : Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;
        if (user == Guid.Empty) return false;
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
