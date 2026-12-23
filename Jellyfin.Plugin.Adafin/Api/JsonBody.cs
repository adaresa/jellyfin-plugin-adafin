using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Adafin.Api;

/// <summary>Reads small JSON request bodies here, so the host's JSON settings never change the contract.</summary>
internal static class JsonBody
{
    /// <summary>The request's JSON object; null when it is not one, or is longer than <paramref name="maxBytes"/>.</summary>
    public static async Task<JsonElement?> ObjectAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        var buffer = new byte[maxBytes + 1];
        var length = 0;
        int read;
        while (length < buffer.Length && (read = await request.Body.ReadAsync(buffer.AsMemory(length), cancellationToken).ConfigureAwait(false)) > 0)
            length += read;
        if (length == 0 || length > maxBytes) return null;
        try
        {
            using var document = JsonDocument.Parse(buffer.AsMemory(0, length));
            return document.RootElement.ValueKind == JsonValueKind.Object ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string? Text(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
