using Jellyfin.Data.Enums;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Adafin.ContinueWatching;

/// <summary>Filter server results; never alter saved progress or Next Up.</summary>
public sealed class ResumeFilter(ContinueRule rule, ContinueWatchingSwitch enabled) : IAsyncActionFilter, IOrderedFilter
{
    // Run outside Enhanced's filters so manual removals stay removed, and both
    // filters operate on the full row before this plugin applies pagination. Just inside
    // the one-card-per-title filter (Manhwa.ManhwaRowsFilter), which groups what this one keeps.
    public const int FilterOrder = int.MinValue + 1;

    public int Order => FilterOrder;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!enabled.Enabled
            || context.ActionDescriptor is not ControllerActionDescriptor descriptor
            || descriptor.ControllerName != "Items"
            || descriptor.ActionName is not ("GetResumeItems" or "GetResumeItemsLegacy"))
        {
            await next();
            return;
        }
        context.ActionArguments.TryGetValue("userId", out var requestedUser);
        context.ActionArguments.TryGetValue("startIndex", out var requestedStart);
        context.ActionArguments.TryGetValue("limit", out var requestedLimit);
        var user = requestedUser as Guid?
            ?? (Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty);
        if (user == Guid.Empty) { await next(); return; }
        var start = requestedStart as int? ?? 0;
        var limit = requestedLimit as int?;
        context.ActionArguments["startIndex"] = 0;
        context.ActionArguments["limit"] = null;
        var executed = await next(); // Jellyfin still enforces authentication and library access.
        if (executed.Exception is not null || executed.Result is not ObjectResult result
            || result.Value is not QueryResult<BaseItemDto> query) return;
        var hidden = rule.Hidden(user, query.Items
            .Select(item => (item.Id, item.Type == BaseItemKind.Episode ? item.SeriesId : null)).ToArray());
        var items = query.Items.Where(item => !hidden.Contains(item.Id)).ToArray();
        var page = items.Skip(Math.Max(0, start));
        if (limit.HasValue) page = page.Take(Math.Max(0, limit.Value));
        result.Value = new QueryResult<BaseItemDto>(start, items.Length, page.ToArray());
    }
}
