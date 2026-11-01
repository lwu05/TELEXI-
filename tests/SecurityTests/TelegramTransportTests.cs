using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Telexi.Services;

internal static class TelegramTransportTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = Path.Combine(root, "transport-audit"),
            ["SiteSettings:TelegramBotToken"] = "fake-test-token", ["SiteSettings:TelegramChatId"] = "12345"
        }).Build();
        using var handler = new FaultHandler();
        using var client = new HttpClient(handler);
        using var notifier = new TelegramNotifier(settings, new EncryptedDriverStore(settings, environment),
            new EncryptedBookingStatusStore(settings, environment), new EncryptedBookingStore(settings, environment),
            NullLogger<TelegramNotifier>.Instance, client);
        handler.Mode = "limited";
        Check(await notifier.SendDriverTestAsync("12345", CancellationToken.None) && handler.Calls == 2,
            "An explicit Telegram 429 is retried once after retry_after");
        handler.Mode = "network"; handler.Calls = 0;
        Check(!await notifier.SendDriverTestAsync("12345", CancellationToken.None) && handler.Calls == 1,
            "Ambiguous Telegram network failures do not resend a potentially delivered notification");
        handler.Mode = "false-ok";
        Check(!await notifier.SendDriverTestAsync("12345", CancellationToken.None),
            "HTTP 200 with Telegram ok=false is not reported as delivered");
        handler.Mode = "malformed";
        Check(!await notifier.SendDriverTestAsync("12345", CancellationToken.None),
            "Malformed Telegram responses fail safely");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class FaultHandler : HttpMessageHandler
    {
        public string Mode = "limited";
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Mode == "network") throw new HttpRequestException("simulated");
            return Task.FromResult(Mode switch
            {
                "limited" when Calls == 1 => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                { Content = JsonContent.Create(new { ok = false, parameters = new { retry_after = 1 } }) },
                "false-ok" => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = false }) },
                "malformed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("invalid") },
                _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true }) }
            });
        }
    }
}
