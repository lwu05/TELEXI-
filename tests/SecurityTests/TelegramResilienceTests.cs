using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Telexi.Services;

internal static class TelegramResilienceTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = Path.Combine(root, "bot-resilience"),
            ["SiteSettings:TelegramBotToken"] = "fake-test-token", ["SiteSettings:TelegramChatId"] = "99999"
        }).Build();
        var clock = new DispatchTestClock(DateTimeOffset.UtcNow);
        var gate = new TelegramCommandGate(clock);
        Check(Enumerable.Range(0, 1000).Count(i => gate.Allow(i.ToString(), false)) == 10
            && gate.Allow("driver", true) && !gate.Allow("driver", true),
            "Unregistered command spam is bounded separately from registered drivers");
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(gate.Allow("driver", true), "A driver's menu becomes available again after the short cooldown");

        var polling = new TelegramPollingState(settings, environment, clock);
        polling.Advance(101);
        using var handler = new PollHandler();
        using var client = new HttpClient(handler);
        var statuses = new EncryptedBookingStatusStore(settings, environment, clock);
        var bookings = new EncryptedBookingStore(settings, environment);
        var drivers = new EncryptedDriverStore(settings, environment);
        using (var notifier = new TelegramNotifier(settings, drivers, statuses, bookings,
            NullLogger<TelegramNotifier>.Instance, client, polling))
        {
            await notifier.StartAsync(CancellationToken.None);
            await handler.Processed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await notifier.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Check(handler.FirstOffset == 101 && handler.Messages == 1,
            "Polling resumes at the checkpoint, skips malformed IDs and ignores repeated updates");
        Check(new TelegramPollingState(settings, environment, clock).Offset == 103,
            "The completed Telegram update checkpoint survives restart");
        settings["SiteSettings:TelegramBotToken"] = "different-bot";
        Check(new TelegramPollingState(settings, environment, clock).Offset == 0,
            "A different bot never inherits another bot's update offset");
        settings["SiteSettings:TelegramBotToken"] = "fake-test-token";
        clock.Advance(TimeSpan.FromDays(7));
        Check(polling.Offset == 0 && new TelegramPollingState(settings, environment, clock).Offset == 0,
            "Polling handles Telegram's randomized update IDs after a week of inactivity");

        using var blockedHandler = new BlockedHandler();
        using var blockedClient = new HttpClient(blockedHandler);
        using var busyBot = new TelegramNotifier(settings, drivers, statuses, bookings,
            NullLogger<TelegramNotifier>.Instance, blockedClient);
        using var cancellation = new CancellationTokenSource();
        var sends = Enumerable.Range(0, 200).Select(_ => busyBot.SendDriverTestAsync("12345", cancellation.Token)).ToArray();
        await blockedHandler.Full.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Check(sends.Count(task => task.IsCompletedSuccessfully && !task.Result) == 64,
                "Eight Telegram requests and 128 queued requests form a hard bound during a slow network");
            var method = typeof(TelegramNotifier).GetMethod("PostAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var acknowledgement = (Task<bool>)method.Invoke(busyBot,
                ["answerCallbackQuery", new { callback_query_id = "test" }, CancellationToken.None])!;
            Check(await acknowledgement.WaitAsync(TimeSpan.FromSeconds(2)),
                "A callback acknowledgement is not blocked behind eight stalled notification sends");
        }
        finally
        {
            cancellation.Cancel();
            try { await Task.WhenAll(sends); }
            catch (OperationCanceledException) { }
        }

        // Simulate interruption between reserving a recipient and recording Telegram's response.
        const string code = "TX261029RESTART1";
        statuses.Register(code, "4-seater");
        statuses.PrepareDispatch(code, true);
        clock.Advance(TimeSpan.FromSeconds(31));
        var pending = statuses.GetDueSevenSeatDispatches().Single(item => item.Code == code);
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        Check(statuses.BeginSevenSeatDelivery(pending, [first]).Contains(first), "Fallback persists its recipient reservation before sending");
        var reloaded = new EncryptedBookingStatusStore(settings, environment, clock);
        var recovered = reloaded.GetDueSevenSeatDispatches().Single(item => item.Code == code);
        Check(recovered.ExcludedDriverIds.Contains(first)
            && reloaded.BeginSevenSeatDelivery(recovered, [first, second]).SetEquals([second]),
            "Restart skips an uncertain recipient and permits the remaining recipient without duplicate sending");
        reloaded.RecordSevenSeatDelivery(recovered, [], completed: false, retryableDriverIds: [second]);
        Check(reloaded.BeginSevenSeatDelivery(recovered, [second]).Contains(second),
            "A definitively rejected attempt can be retried without resending uncertain attempts");
    }

    private static void Check(bool value, string message)
    {
        if (!value) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class PollHandler : HttpMessageHandler
    {
        public long? FirstOffset;
        public int Messages;
        public TaskCompletionSource Processed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var payload = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (request.RequestUri!.Segments[^1] != "getUpdates")
            {
                Messages++;
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) };
            }
            var offset = payload.RootElement.GetProperty("offset").GetInt64();
            FirstOffset ??= offset;
            if (offset >= 103)
            {
                Processed.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return new(HttpStatusCode.OK) { Content = new StringContent("""
                {"ok":true,"result":[null,{"update_id":"bad"},
                {"update_id":101,"message":{"text":"/start","chat":{"type":"private","id":"bad"}}},
                {"update_id":102,"message":{"text":"/start","chat":{"type":"private","id":12345}}},
                {"update_id":102,"message":{"text":"/start","chat":{"type":"private","id":54321}}}]}
                """) };
        }
    }

    private sealed class BlockedHandler : HttpMessageHandler
    {
        private int _active;
        public TaskCompletionSource Full { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Segments[^1] == "sendMessage")
            {
                if (Interlocked.Increment(ref _active) == 8) Full.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) };
        }
    }
}
