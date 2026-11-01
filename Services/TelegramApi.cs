using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.RateLimiting;

namespace Telexi.Services;

public sealed partial class TelegramNotifier
{
    private sealed record ApiDelivery(JsonDocument? Document, bool Retryable = false);
    private readonly ConcurrencyLimiter _apiSlots = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = 8, QueueLimit = 128, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });
    // Callback acknowledgements have their own small budget so broadcasts cannot queue them out.
    private readonly ConcurrencyLimiter _callbackSlots = new(new ConcurrencyLimiterOptions
    {
        PermitLimit = 2, QueueLimit = 16, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });
    private readonly TokenBucketRateLimiter _callbackRate = new(new TokenBucketRateLimiterOptions
    {
        TokenLimit = 4, TokensPerPeriod = 4, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        AutoReplenishment = true, QueueLimit = 2, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });
    private readonly TokenBucketRateLimiter _apiRate = new(new TokenBucketRateLimiterOptions
    {
        TokenLimit = 20, TokensPerPeriod = 20, ReplenishmentPeriod = TimeSpan.FromSeconds(1),
        AutoReplenishment = true, QueueLimit = 8, QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    private async Task<JsonDocument?> SendApiAsync(string method, object payload, CancellationToken cancellationToken)
        => (await SendApiResultAsync(method, payload, cancellationToken)).Document;

    private async Task<ApiDelivery> SendApiResultAsync(string method, object payload, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_token)) return new(null);
        try
        {
            var callback = method == "answerCallbackQuery";
            using var slot = await (callback ? _callbackSlots : _apiSlots).AcquireAsync(1, cancellationToken);
            if (!slot.IsAcquired) return new(null, Retryable: true);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                using var lease = await (callback ? _callbackRate : _apiRate).AcquireAsync(1, cancellationToken);
                if (!lease.IsAcquired) return new(null, Retryable: true);
                var response = await _client.PostAsJsonAsync(Api(method), payload, cancellationToken);
                using (response)
                {
                    JsonDocument json;
                    try { json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)); }
                    catch (JsonException) { return new(null); }
                    var root = json.RootElement;
                    if (response.IsSuccessStatusCode && root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                        return new(json);
                    // Repeating an edit after a retry is successful when Telegram already has that content.
                    if (response.StatusCode == HttpStatusCode.BadRequest && method.StartsWith("editMessage", StringComparison.Ordinal)
                        && root.ValueKind == JsonValueKind.Object && root.TryGetProperty("description", out var description)
                        && description.ValueKind == JsonValueKind.String
                        && description.GetString()!.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
                        return new(json);
                    var retry = 0;
                    if (response.StatusCode == HttpStatusCode.TooManyRequests && root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                        && parameters.TryGetProperty("retry_after", out var retryAfter) && retryAfter.ValueKind == JsonValueKind.Number)
                        retryAfter.TryGetInt32(out retry);
                    json.Dispose();
                    if (attempt == 0 && retry is > 0 and <= 5)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(retry), cancellationToken);
                        continue;
                    }
                    // A structured rejection is safe to retry; ambiguous responses are not.
                    return new(null, Retryable: response.StatusCode == HttpStatusCode.TooManyRequests && retry is > 0 and <= 5);
                }
            }
        }
        // Do not retry an ambiguous network failure: Telegram may already have delivered the message.
        catch (HttpRequestException) { }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested) { }
        return new(null);
    }

    public override void Dispose()
    {
        base.Dispose();
        _apiRate.Dispose();
        _apiSlots.Dispose();
        _callbackRate.Dispose();
        _callbackSlots.Dispose();
    }
}
