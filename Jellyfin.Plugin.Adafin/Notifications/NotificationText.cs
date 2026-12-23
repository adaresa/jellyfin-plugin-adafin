using System.Globalization;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Adafin.Manhwa;

namespace Jellyfin.Plugin.Adafin.Notifications;

/// <summary>What one person is told once: its text, its kind and what a tap or button acts on (<c>docs/api.md</c>).</summary>
public sealed record PushMessage(string Title, string Body, string Family, JsonObject Data)
{
    /// <summary>About one series, so the message can offer to turn that series off.</summary>
    public bool AboutSeries => Data.ContainsKey("seriesId");
}

public enum NewsKind { Episode, Movie, Chapter }

/// <summary>One new item for one person. A movie's <see cref="Group"/> is itself; others group by series.</summary>
public sealed record News(NewsKind Kind, Guid Item, Guid Group, string GroupName)
{
    public string? Name { get; init; }
    public int? Season { get; init; }
    public int? Number { get; init; }
    public int? NumberEnd { get; init; }
    /// <summary>The chapter's number as the app shows it ("53.5"); absent when it has none.</summary>
    public string? Chapter { get; init; }
}

/// <summary>Turns what is new for one person into as few messages as say it. Pure.</summary>
public static class NotificationText
{
    /// <summary>More series or movies of one kind than this at once become a single message.</summary>
    public const int MostAtOnce = 3;
    private const int LongestTitle = 100;
    private const int LongestBody = 240;

    public static IReadOnlyList<PushMessage> For(IEnumerable<News> news)
    {
        var messages = new List<PushMessage>();
        foreach (var kind in news.GroupBy(item => item.Kind).OrderBy(kind => kind.Key))
        {
            var groups = Groups(kind);
            if (groups.Length > MostAtOnce) messages.Add(Summary(kind.Key, groups));
            else messages.AddRange(groups.Select(One));
        }
        return messages;
    }

    /// <summary>The titles that get a message of their own: a summary may leave one unnamed.</summary>
    public static IEnumerable<Guid> OnTheirOwn(IEnumerable<News> news) =>
        news.GroupBy(item => item.Kind).Select(Groups).Where(groups => groups.Length <= MostAtOnce).SelectMany(groups => groups.Select(group => group[0].Group));

    private static News[][] Groups(IEnumerable<News> kind) => kind.GroupBy(item => item.Group).Select(group => group.ToArray()).ToArray();

    private static PushMessage One(News[] group) => group[0].Kind switch
    {
        NewsKind.Movie => Message(group[0].GroupName, "New movie", Movie(group[0].Item)),
        NewsKind.Chapter => Message(group[0].GroupName, Chapters(group), Series("Chapter", group[0].Group)),
        _ => Episodes(group),
    };

    private static PushMessage Episodes(News[] group)
    {
        var first = group[0];
        var data = Series("Episode", first.Group);
        if (group.Length == 1)
        {
            data["id"] = ManhwaDocuments.Id(first.Item);
            return Message(first.GroupName, "New episode" + Label(first), data);
        }
        var seasons = group.Select(item => item.Season).Distinct().ToArray();
        if (seasons is not [{ } season]) return Message(first.GroupName, Count(group.Length, "new episodes"), data);
        data["seasonIndex"] = season;
        return Message(first.GroupName,
            season == 0 ? Count(group.Length, "new specials") : Count(group.Length, "new episodes") + " in season " + Text(season), data);
    }

    private static string Label(News episode)
    {
        // "Episode 5" says nothing the number doesn't.
        var name = string.IsNullOrWhiteSpace(episode.Name) || episode.Name.StartsWith("Episode ", StringComparison.OrdinalIgnoreCase)
            ? null : episode.Name.Trim();
        if (episode.Season is not { } season || episode.Number is not { } number) return name is null ? string.Empty : ": " + name;
        var place = "S" + Text(season) + " E" + Text(number) + (episode.NumberEnd is { } end && end > number ? "–" + Text(end) : string.Empty);
        return ": " + place + (name is null ? string.Empty : ", " + name);
    }

    private static string Chapters(News[] group)
    {
        var numbers = group.Select(item => item.Chapter).OfType<string>().Distinct()
            .OrderBy(number => decimal.TryParse(number, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : decimal.MaxValue).ToArray();
        if (group.Length == 1) return numbers.Length == 1 ? "Chapter " + numbers[0] + " is out" : "A new chapter is out";
        if (numbers.Length != group.Length) return Count(group.Length, "new chapters");
        if (numbers.Length == 2) return "Chapters " + numbers[0] + " and " + numbers[1] + " are out";
        // Only an unbroken run reads as one: "42–44" must not claim a chapter that isn't there.
        var run = numbers.Select(number => int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : (int?)null).ToArray();
        return run.All(value => value is not null) && run[^1] - run[0] == run.Length - 1
            ? "Chapters " + numbers[0] + "–" + numbers[^1] + " are out"
            : Count(group.Length, "new chapters");
    }

    private static PushMessage Summary(NewsKind kind, News[][] groups)
    {
        var names = groups.Select(group => group[0].GroupName).Order(StringComparer.CurrentCultureIgnoreCase).ToArray();
        var title = kind switch
        {
            NewsKind.Movie => Count(groups.Length, "new movies"),
            NewsKind.Chapter => "New chapters in " + Text(groups.Length) + " series",
            _ => "New episodes in " + Text(groups.Length) + " shows",
        };
        return Message(title, string.Join(", ", names.Take(MostAtOnce)) + " and " + Text(names.Length - MostAtOnce) + " more", new JsonObject());
    }

    /// <summary>What became of a request; null for an outcome nobody is told about.</summary>
    public static PushMessage? Request(string outcome, string title, string? mediaType, Guid? item)
    {
        var body = outcome switch
        {
            "available" => mediaType switch
            {
                "manhwa" => "Your request is ready to read",
                _ => "Your request is ready to watch",
            },
            "approved" => "Your request was approved",
            "declined" => "Your request was declined",
            _ => null,
        };
        if (body is null) return null;
        var data = item is not { } id ? new JsonObject() : mediaType switch
        {
            "movie" => Movie(id),
            "manhwa" => Series("Chapter", id),
            _ => Series("Episode", id),
        };
        return new PushMessage(Cut(title, LongestTitle), body, NotificationEvents.RequestsFamily, data);
    }

    private static PushMessage Message(string title, string body, JsonObject data) =>
        new(Cut(title, LongestTitle), Cut(body, LongestBody), NotificationEvents.NewContentFamily, data);

    private static JsonObject Movie(Guid id) => new() { ["type"] = "Movie", ["id"] = ManhwaDocuments.Id(id) };

    private static JsonObject Series(string type, Guid id) => new() { ["type"] = type, ["seriesId"] = ManhwaDocuments.Id(id) };

    private static string Count(int count, string what) => Text(count) + " " + what;

    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    private static string Cut(string text, int longest)
    {
        if (text.Length <= longest) return text;
        // Never through the middle of a character made of two.
        var end = char.IsHighSurrogate(text[longest - 2]) ? longest - 2 : longest - 1;
        return text[..end].TrimEnd() + "…";
    }
}
