using System.Reflection;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Adafin.Tests;

public sealed class TestClock : TimeProvider
{
    public double Seconds { get; set; }
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => (long)(Seconds * TimestampFrequency);
}

/// <summary>A stand-in for a Jellyfin interface: every call goes to one handler.</summary>
public class Proxy<T> : DispatchProxy where T : class
{
    public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = null!;
    protected override object? Invoke(MethodInfo? method, object?[]? arguments) => Handler(method!, arguments);
    public static T Make(Func<MethodInfo, object?[]?, object?> handler)
    {
        var result = Create<T, Proxy<T>>();
        ((Proxy<T>)(object)result).Handler = handler;
        return result;
    }
}

public sealed record ResumeFixture(Guid[] Items);

/// <summary>Stands in for Jellyfin's Items controller: same controller and action names, fixed rows.</summary>
[ApiController]
public sealed class ItemsController(ResumeFixture fixture) : ControllerBase
{
    [HttpGet("/test/resume")]
    public ActionResult<QueryResult<BaseItemDto>> GetResumeItems(Guid? userId, int? startIndex, int? limit) => Page(startIndex, limit);

    [HttpGet("/test/resume-legacy")]
    public ActionResult<QueryResult<BaseItemDto>> GetResumeItemsLegacy(Guid? userId, int? startIndex, int? limit) => Page(startIndex, limit);

    [HttpGet("/test/nextup")]
    public ActionResult<QueryResult<BaseItemDto>> GetNextUp(int? startIndex, int? limit) => Page(startIndex, limit);

    private QueryResult<BaseItemDto> Page(int? start, int? limit) => new(start ?? 0, fixture.Items.Length,
        fixture.Items.Skip(start ?? 0).Take(limit ?? int.MaxValue).Select(id => new BaseItemDto { Id = id }).ToArray());
}
