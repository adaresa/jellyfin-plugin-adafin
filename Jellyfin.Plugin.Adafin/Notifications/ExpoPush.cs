using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Adafin.Notifications;

/// <summary>
/// Sends through Expo's push service, which passes messages on to Apple and Google
/// (https://docs.expo.dev/push-notifications/sending-notifications/). Tries again when the service is busy or away,
/// and asks later what became of each message, so a phone that is gone is forgotten. Tokens are never logged.
/// </summary>
public sealed partial class ExpoPush(Func<HttpClient> client, NotificationStore store, TimeProvider clock, ILogger logger)
{
    public static readonly Uri SendUrl = new("https://exp.host/--/api/v2/push/send");
    public static readonly Uri ReceiptsUrl = new("https://exp.host/--/api/v2/push/getReceipts");
    /// <summary>The service's own limits for one request.</summary>
    public const int MostMessages = 100;
    public const int MostReceipts = 1000;
    /// <summary>How long the service asks to wait before reading receipts, and how long it keeps them.</summary>
    public static readonly TimeSpan ReceiptAfter = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ReceiptKept = TimeSpan.FromHours(24);
    /// <summary>A phone that was off for longer is not told: the news is old by then.</summary>
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(2);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private const int MostAnswer = 4 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly List<(string Ticket, string Token, DateTimeOffset At)> _receipts = [];
    private DateTimeOffset _receiptsAskedAt;

    /// <summary>The waits before the second and third try.</summary>
    internal TimeSpan[] Waits { get; init; } = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30)];

    /// <summary>What happened since Jellyfin started, for an admin checking that delivery works.</summary>
    public PushStatus Status { get; private set; } = new(0, 0, 0, null);

    [GeneratedRegex(@"^Expo(nent)?PushToken\[[A-Za-z0-9_:%.-]{1,200}\]$")]
    private static partial Regex TokenPattern();

    public static bool IsToken(string? value) => value is not null && TokenPattern().IsMatch(value);

    public static JsonObject Payload(PushDevice device, PushMessage message)
    {
        var payload = new JsonObject
        {
            ["to"] = device.Token,
            ["title"] = message.Title,
            ["body"] = message.Body,
            ["data"] = message.Data.DeepClone(),
            ["sound"] = "default",
            ["ttl"] = (int)Lifetime.TotalSeconds,
        };
        // A message to an Android channel the app never made is not shown, so only for apps that say they made them.
        if (device.Channels >= 1) payload["channelId"] = message.Family;
        if (device.Categories >= 1) payload["categoryId"] = message.AboutSeries && message.Family == NotificationEvents.NewContentFamily ? "episode" : "general";
        return payload;
    }

    public async Task SendAsync(IReadOnlyList<(PushDevice Device, PushMessage Message)> messages, CancellationToken cancellationToken)
    {
        foreach (var batch in messages.Chunk(MostMessages)) await SendBatchAsync(batch, cancellationToken).ConfigureAwait(false);
    }

    private async Task SendBatchAsync((PushDevice Device, PushMessage Message)[] batch, CancellationToken cancellationToken)
    {
        var payload = new JsonArray(batch.Select(item => (JsonNode)Payload(item.Device, item.Message)).ToArray());
        var (answer, refused) = await PostAsync(SendUrl, payload, cancellationToken).ConfigureAwait(false);
        if (refused && batch.Length > 1)
        {
            // One token the service won't take (another app's, say) refuses the whole request: the others still go.
            foreach (var item in batch) await SendBatchAsync([item], cancellationToken).ConfigureAwait(false);
            return;
        }
        if (answer?["data"] is not JsonArray tickets || tickets.Count != batch.Length)
        {
            Failed(batch.Length, refused ? Code(answer) : "Unreachable");
            return;
        }
        var now = clock.GetUtcNow();
        for (var i = 0; i < batch.Length; i++)
        {
            var token = batch[i].Device.Token;
            if (Text(tickets[i], "status") == "ok" && Text(tickets[i], "id") is { Length: > 0 } ticket)
            {
                lock (_gate)
                {
                    _receipts.Add((ticket, token, now));
                    Status = Status with { Accepted = Status.Accepted + 1 };
                }
            }
            else Refused(token, tickets[i]);
        }
    }

    /// <summary>Asks what became of messages sent a while ago.</summary>
    public async Task CheckReceiptsAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        (string Ticket, string Token, DateTimeOffset At)[] due;
        lock (_gate)
        {
            if (now - _receiptsAskedAt < TimeSpan.FromMinutes(1)) return;
            _receipts.RemoveAll(receipt => now - receipt.At > ReceiptKept);
            due = _receipts.Where(receipt => now - receipt.At >= ReceiptAfter).Take(MostReceipts).ToArray();
            if (due.Length == 0) return;
            _receiptsAskedAt = now;
        }
        var ids = new JsonArray(due.Select(receipt => (JsonNode)receipt.Ticket).ToArray());
        var (answer, _) = await PostAsync(ReceiptsUrl, new JsonObject { ["ids"] = ids }, cancellationToken).ConfigureAwait(false);
        if (answer?["data"] is not JsonObject receipts) return; // asked again until the service drops them
        foreach (var (ticket, token, _) in due)
        {
            // No receipt: the service has no word yet, or lost it. Asking once is enough.
            if (receipts[ticket] is not { } receipt) continue;
            if (Text(receipt, "status") == "ok") lock (_gate) Status = Status with { Delivered = Status.Delivered + 1 };
            else Refused(token, receipt);
        }
        var asked = due.Select(receipt => receipt.Ticket).ToHashSet();
        lock (_gate) _receipts.RemoveAll(receipt => asked.Contains(receipt.Ticket));
    }

    private void Refused(string token, JsonNode? answer)
    {
        var error = Text(answer?["details"], "error") ?? "Unknown";
        // The app was removed, or its notifications turned off. It registers again when it comes back.
        if (error == "DeviceNotRegistered") store.Forget(token);
        Failed(1, error);
    }

    private void Failed(int count, string error)
    {
        lock (_gate) Status = Status with { Failed = Status.Failed + count, LastError = error };
        logger.LogWarning("{Count} phone notification(s) were not delivered ({Error}).", count, error);
    }

    /// <summary>The service's answer, or null when it gave none; and whether it refused the request itself.</summary>
    private async Task<(JsonNode? Answer, bool Refused)> PostAsync(Uri url, JsonNode body, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(Timeout);
                using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
                request.Headers.Accept.ParseAdd("application/json");
                using var response = await client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.TooManyRequests && (int)response.StatusCode < 500)
                {
                    if (response.Content.Headers.ContentLength > MostAnswer) return (null, false);
                    var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
                    await using (stream.ConfigureAwait(false))
                        return (await JsonNode.ParseAsync(stream, cancellationToken: limit.Token).ConfigureAwait(false), !response.IsSuccessStatusCode);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Tried again below.
            }
            if (attempt >= Waits.Length) return (null, false);
            await Task.Delay(Waits[attempt], cancellationToken).ConfigureAwait(false);
        }
    }

    private static string Code(JsonNode? answer) =>
        answer?["errors"] is JsonArray { Count: > 0 } errors && Text(errors[0], "code") is { } code ? code : "Refused";

    private static string? Text(JsonNode? node, string name) =>
        node is JsonObject item && item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}

/// <summary>Counts since start: taken by the push service, handed to Apple or Google, and failed.</summary>
public sealed record PushStatus(int Accepted, int Delivered, int Failed, string? LastError);
