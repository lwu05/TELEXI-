using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Telexi.Controllers;
using Telexi.Models;
using Telexi.Services;

internal static class SubmissionTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = Path.Combine(root, "submissions"),
            ["SiteSettings:TelegramBotToken"] = "test-token", ["SiteSettings:TelegramChatId"] = "99999"
        }).Build();
        var statuses = new EncryptedBookingStatusStore(settings, environment);
        var bookings = new EncryptedBookingStore(settings, environment);
        var drivers = new EncryptedDriverStore(settings, environment);
        var guard = new BookingSubmissionGuard();
        using var handler = new RecordingTelegramHandler();
        using var client = new HttpClient(handler);
        using var notifier = new TelegramNotifier(settings, drivers, statuses, bookings, NullLogger<TelegramNotifier>.Instance, client);
        using var cache = new RouteCache();
        var quote = new QuoteService(new VietmapClient(settings), cache, new PricingOptions());
        var verifier = new VerifiedMapPoint(new EphemeralDataProtectionProvider());
        BookingController Controller() => new(bookings, notifier, quote, guard, statuses, verifier, NullLogger<BookingController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        BookingRequest Request() => new()
        {
            CustomerName = "Khách kiểm thử", PhoneNumber = "0901234567", PickupLocation = "Điểm đón thử",
            DropoffLocation = "Điểm đến thử", ServiceType = "4-seater", RequestId = Guid.NewGuid()
        };
        var responses = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Controller().Create(Request())));
        Check(responses.All(response => response is OkObjectResult), "Thirty-two concurrent controller submissions persist successfully with fake Telegram");
        var codes = responses.Cast<OkObjectResult>().Select(result => JsonSerializer.SerializeToElement(result.Value).GetProperty("bookingCode").GetString()!).ToArray();
        Check(codes.Distinct().Count() == 32 && (await bookings.ReadHistoryAsync(1, 50, new HashSet<string>(), CancellationToken.None)).Summary.TotalCount == 32,
            "Concurrent submissions have unique server-generated codes with no lost bookings");
        var same = Request();
        var duplicates = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Controller().Create(same)));
        Check((await bookings.ReadHistoryAsync(1, 50, new HashSet<string>(), CancellationToken.None)).Summary.TotalCount == 33
            && duplicates.All(result => result is OkObjectResult or ConflictObjectResult),
            "Sixteen repeated submits create only one booking and return safe retry results");
        var storedResult = duplicates.OfType<OkObjectResult>().First();
        var duplicateCode = JsonSerializer.SerializeToElement(storedResult.Value).GetProperty("bookingCode").GetString()!;
        Check(handler.SendCount(duplicateCode, "99999") == 0,
            "HTTP commits a durable notification intent without waiting for Telegram");
        var worker = new InitialBookingNotificationService(bookings, notifier, NullLogger<InitialBookingNotificationService>.Instance);
        await worker.ProcessPendingAsync(CancellationToken.None);
        await worker.ProcessPendingAsync(CancellationToken.None);
        Check(handler.SendCount(duplicateCode, "99999") == 1, "Duplicate submissions do not duplicate operator notifications");
        var freshGuard = new BookingSubmissionGuard();
        await new EncryptedBookingStore(settings, environment).RestoreSubmissionsAsync(freshGuard, CancellationToken.None);
        var recoveredController = new BookingController(bookings, notifier, quote, freshGuard, statuses, verifier,
            NullLogger<BookingController>.Instance)
        { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        var recovered = (OkObjectResult)await recoveredController.Create(same);
        var recoveredData = JsonSerializer.SerializeToElement(recovered.Value);
        Check(recoveredData.GetProperty("bookingCode").GetString() == duplicateCode
            && recoveredData.GetProperty("statusToken").GetString()
                == JsonSerializer.SerializeToElement(storedResult.Value).GetProperty("statusToken").GetString()
            && handler.SendCount(duplicateCode, "99999") == 1,
            "Restart restores the exact committed booking and tracking token without notifying Telegram again");
        same.CustomerName = "Tên khác";
        Check(await Controller().Create(same) is ConflictObjectResult, "Changed input cannot retrieve a previous submission's tracking credentials");
        Check(await recoveredController.Create(same) is ConflictObjectResult,
            "Restart does not let changed input obtain another submission's tracking token");
        var forgedJson = JsonSerializer.SerializeToNode(Request())!;
        forgedJson["Code"] = "FORGED"; forgedJson["CreatedAt"] = "2000-01-01T00:00:00Z";
        forgedJson["DistanceKm"] = 1; forgedJson["EstimatedLow"] = 1;
        var result = (OkObjectResult)await Controller().Create(forgedJson.Deserialize<BookingRequest>());
        var actualCode = JsonSerializer.SerializeToElement(result.Value).GetProperty("bookingCode").GetString()!;
        var actual = await bookings.FindByCodeAsync(actualCode, CancellationToken.None);
        Check(actual is { DistanceKm: null, EstimatedLow: null } && actual.Code != "FORGED"
            && actual.CreatedAt > DateTimeOffset.UtcNow.AddMinutes(-1), "Client-added price, distance, code and creation time are ignored");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private sealed class PricingOptions : IOptionsMonitor<PricingConfig>
    {
        public PricingConfig CurrentValue { get; } = new();
        public PricingConfig Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<PricingConfig, string?> listener) => null;
    }
}
