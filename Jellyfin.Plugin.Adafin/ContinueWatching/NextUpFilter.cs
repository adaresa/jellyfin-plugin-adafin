using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Jellyfin.Plugin.Adafin.ContinueWatching;

/// <summary>
/// Keeps a show out of Jellyfin's Next Up row while its only try is held back from Continue Watching
/// (<see cref="ContinueRule.HeldShows"/>): Jellyfin would offer the show's first episode in its place. A request for
/// one show, as on its own page, is answered as Jellyfin answers it.
/// </summary>
public sealed class NextUpFilter(ContinueRule rule, ContinueWatchingSwitch enabled) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var executed = await next(); // Jellyfin still enforces authentication and library access.
        if (!enabled.Enabled
            || context.ActionDescriptor is not ControllerActionDescriptor { ControllerName: "TvShows", ActionName: "GetNextUp" }
            || Argument("seriesId") is not null
            || executed.Exception is not null || executed.Result is not ObjectResult result
            || result.Value is not QueryResult<BaseItemDto> query) return;
        var user = Argument("userId")
            ?? (Guid.TryParse(context.HttpContext.User.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty);
        if (user == Guid.Empty) return;
        var held = rule.HeldShows(user, query.Items.Select(item => item.SeriesId).OfType<Guid>());
        if (held.Count == 0) return;
        var items = query.Items.Where(item => item.SeriesId is not { } show || !held.Contains(show)).ToArray();
        // The page is not filled up again: a held show is rare, and asking for every show's next up is slow.
        result.Value = new QueryResult<BaseItemDto>(query.StartIndex, Math.Max(0, query.TotalRecordCount - (query.Items.Count - items.Length)), items);

        Guid? Argument(string name) => context.ActionArguments.TryGetValue(name, out var value) ? value as Guid? : null;
    }
}
