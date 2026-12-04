using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Adafin.Configuration;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>
/// Builds the public capability document (<c>docs/api.md</c>). Pure: configuration in, JSON out.
/// It never carries user data or credentials, since anyone may read it.
/// </summary>
public static class CapabilitiesDocument
{
    public const int Schema = 1;

    /// <summary>The manhwa API this plugin serves.</summary>
    public const int ManhwaApi = 2;

    /// <summary>Feature names this plugin serves itself.</summary>
    public static readonly IReadOnlyList<string> OwnFeatures = ["seerr"];

    private static readonly JsonDocumentOptions ParseOptions = new() { AllowDuplicateProperties = false };

    /// <summary>The document, or null when the admin has switched it off.</summary>
    public static JsonObject? Build(PluginConfiguration config, string pluginVersion)
    {
        if (!config.CapabilitiesEnabled) return null;
        var features = ExternalFeatures(config.ExternalFeatures) ?? new JsonObject();
        // Names this plugin serves are its alone: an external entry never stands in for one, even when the
        // plugin's own value is unset, since only the plugin's value is validated.
        foreach (var name in OwnFeatures) features.Remove(name);
        if (SeerrUrl(config.SeerrUrl) is { } seerr) features["seerr"] = new JsonObject { ["url"] = seerr };
        if (config.ManhwaEnabled) AddManhwa(features);
        return new JsonObject
        {
            ["schema"] = Schema,
            ["plugin"] = new JsonObject { ["name"] = Plugin.PluginName, ["version"] = pluginVersion },
            ["features"] = features,
        };
    }

    /// <summary>
    /// Offers manhwa api 2. An admin's external <c>manhwa</c> entry at another api (the older bridge) stays the
    /// entry older apps read, and api 2 is listed in its <c>also</c> (replacing an api 2 entry there; entries that
    /// are not objects are dropped); otherwise api 2 is the entry.
    /// </summary>
    private static void AddManhwa(JsonObject features)
    {
        var own = new JsonObject { ["api"] = ManhwaApi, ["base"] = "manhwa" };
        if (features["manhwa"] is JsonObject external && Api(external) is { } api && api != ManhwaApi)
        {
            var also = new JsonArray();
            if (external["also"] is JsonArray listed)
                foreach (var entry in listed)
                    if (entry is JsonObject other && Api(other) != ManhwaApi) also.Add(other.DeepClone());
            also.Add(own);
            external["also"] = also;
            return;
        }
        features["manhwa"] = own;
    }

    private static int? Api(JsonObject feature) =>
        feature["api"] is JsonValue value && value.TryGetValue<int>(out var api) ? api : null;

    /// <summary>An absolute http(s) URL with a host and nothing else (no credentials, query or fragment); otherwise null.</summary>
    public static string? SeerrUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var url)) return null;
        if (url.Scheme is not ("http" or "https") || string.IsNullOrEmpty(url.Host)
            || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0) return null;
        return url.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    /// <summary>
    /// The admin's external features: a JSON object whose values are objects. Entries that are not objects are
    /// dropped; anything that is not such an object, or that repeats a name at any depth, is ignored whole, so a
    /// typo never breaks the document.
    /// </summary>
    public static JsonObject? ExternalFeatures(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            if (JsonNode.Parse(value, documentOptions: ParseOptions) is not JsonObject source) return null;
            var features = new JsonObject();
            foreach (var (name, feature) in source)
                if (name.Trim().Length > 0 && feature is JsonObject) features[name] = feature.DeepClone();
            return features;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
