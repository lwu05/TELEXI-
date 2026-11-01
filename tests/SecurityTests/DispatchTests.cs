using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Telexi.Models;
using Telexi.Services;

internal static class DispatchTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key,
            ["Security:DataDirectory"] = Path.Combine(root, "priority"),
            ["SiteSettings:TelegramBotToken"] = "test-token",
            ["SiteSettings:TelegramChatId"] = "99999"
        }).Build();
        var clock = new DispatchTestClock(DateTimeOffset.UtcNow);
        var statuses = new EncryptedBookingStatusStore(settings, environment, clock);
        var bookings = new EncryptedBookingStore(settings, environment);
        var drivers = new EncryptedDriverStore(settings, environment);
        drivers.Add("Xe bốn", "12345", "0900000000", 4, "Sedan", "76A-11111");
        drivers.Add("Xe bảy A", "12346", "0900000001", 7, "SUV", "76A-22222");
        drivers.Add("Xe bảy B", "12347", "0900000002", 7, "MPV", "76A-33333");
        var four = drivers.GetAll().Single(driver => driver.SeatCount == 4);
        var seven = drivers.GetAll().Where(driver => driver.SeatCount == 7).ToArray();
        var plan = DriverDispatchRules.Plan("4-seater", drivers.GetAll(), new HashSet<Guid>());
        Check(plan.Immediate.Single().Id == four.Id && plan.Deferred.Count == 2,
            "Four-seat bookings notify the registered four-seat group first");
        Check(DriverDispatchRules.Plan("7-seater", drivers.GetAll(), new HashSet<Guid>()).Immediate
            .All(driver => driver.SeatCount == 7), "Seven-seat bookings never notify four-seat drivers");
        Check(!DriverDispatchRules.CanServe("4-seater", four with { SeatCount = null })
            && !DriverDispatchRules.CanServe("4-seater", four with { SeatCount = 16 })
            && !DriverDispatchRules.CanServe("7-seater", four)
            && !DriverDispatchRules.CanServe("4-seater", four with { ChatId = "-12345" }),
            "Unknown vehicle groups and shared chats cannot receive bookable trips");
        Check(!Validator.TryValidateProperty(5, new ValidationContext(new DriverDetailsInput())
            { MemberName = nameof(DriverDetailsInput.SeatCount) }, []),
            "Admin input rejects vehicle groups other than four or seven");

        using var transport = new RecordingTelegramHandler();
        using var client = new HttpClient(transport);
        using var notifier = new TelegramNotifier(settings, drivers, statuses, bookings,
            NullLogger<TelegramNotifier>.Instance, client);
        async Task<string> SaveAsync(string code, string serviceType)
        {
            var token = statuses.Register(code, serviceType);
            await bookings.SaveAsync(new Booking(code, "Khách thử", "0901234567", "Điểm đón", "Điểm đến",
                serviceType, null, clock.GetUtcNow(), null, null, null, null, false, false, false, null, null),
                CancellationToken.None);
            return token;
        }

        const string priorityCode = "TX261029AAAABBBB";
        var token = await SaveAsync(priorityCode, "4-seater");
        var booking = (await bookings.FindByCodeAsync(priorityCode, CancellationToken.None))!;
        var delivery = await notifier.SendBookingAsync(booking, CancellationToken.None);
        Check(delivery.DriversSent == 1 && delivery.MoreDriversPending
            && transport.SendCount(priorityCode, four.ChatId) == 1
            && seven.All(driver => transport.SendCount(priorityCode, driver.ChatId) == 0),
            "Telegram sends one primary message without waiting for the fallback window");
        Check(statuses.TryAccept(priorityCode, seven[0]) == BookingClaimResult.FourSeatPriority,
            "A seven-seat driver cannot bypass priority using an old button");
        clock.Advance(TimeSpan.FromSeconds(29));
        Check(!statuses.GetDueSevenSeatDispatches().Any(item => item.Code == priorityCode),
            "Fallback stays closed before thirty seconds");
        clock.Advance(TimeSpan.FromSeconds(1));
        var pending = statuses.GetDueSevenSeatDispatches().Single(item => item.Code == priorityCode);
        var reloaded = new EncryptedBookingStatusStore(settings, environment, clock);
        Check(reloaded.GetDueSevenSeatDispatches().Any(item => item.Code == priorityCode),
            "Pending fallback survives an application restart");
        transport.FailedChats.Add(seven[1].ChatId);
        await notifier.SendSevenSeatFallbackAsync(pending, CancellationToken.None);
        Check(!statuses.GetDueSevenSeatDispatches().Any(item => item.Code == priorityCode),
            "Fallback does not keep retrying an ambiguous server response");
        transport.FailedChats.Clear();
        await notifier.SendSevenSeatFallbackAsync(pending, CancellationToken.None);
        Check(transport.SendCount(priorityCode, seven[0].ChatId) == 1
            && transport.SendCount(priorityCode, seven[1].ChatId) == 1
            && transport.SendCount(priorityCode, "99999") == 1,
            "Repeated fallback work does not duplicate successful or ambiguous notifications");
        Check(statuses.TryAccept(priorityCode, seven[0]) == BookingClaimResult.Accepted
            && statuses.GetStatus(priorityCode, token)?.Assignment?.SeatCount == 7,
            "A seven-seat car can accept a four-seat request after priority and stores its actual group");
        Check(statuses.TryRelease(priorityCode, seven[0].Id, out _) == DispatchActionResult.Updated
            && statuses.PrepareDispatch(priorityCode, true), "Redispatch starts a new priority window");
        statuses.RecordSevenSeatDelivery(pending, [seven[1].Id], completed: true);
        clock.Advance(TimeSpan.FromSeconds(30));
        var reopened = statuses.GetDueSevenSeatDispatches().Single(item => item.Code == priorityCode);
        Check(reopened.ExcludedDriverIds.Contains(seven[0].Id) && reopened.NotifiedDriverIds.Count == 0,
            "A stale fallback cannot overwrite a new dispatch or reinvite a released driver");
        await notifier.SendSevenSeatFallbackAsync(reopened, CancellationToken.None);
        Check(transport.SendCount(priorityCode, seven[1].ChatId) == 2,
            "A redispatched trip sends a fresh notification to the remaining seven-seat driver");
        Check(statuses.TryAccept(priorityCode, four) == BookingClaimResult.Accepted,
            "Four-seat drivers remain eligible when the fallback group opens");
        statuses.TryProgress(priorityCode, four.Id, DriverTripAction.PickedUp);
        statuses.TryProgress(priorityCode, four.Id, DriverTripAction.Completed);

        const string wonCode = "TX261029CCCCDDDD";
        await SaveAsync(wonCode, "4-seater");
        await notifier.SendBookingAsync((await bookings.FindByCodeAsync(wonCode, CancellationToken.None))!, CancellationToken.None);
        statuses.TryAccept(wonCode, four);
        clock.Advance(TimeSpan.FromSeconds(35));
        Check(!statuses.GetDueSevenSeatDispatches().Any(item => item.Code == wonCode),
            "Primary acceptance cancels delayed seven-seat notifications");
        statuses.TryProgress(wonCode, four.Id, DriverTripAction.PickedUp);
        statuses.TryProgress(wonCode, four.Id, DriverTripAction.Completed);

        const string sevenCode = "TX261029EEEEFFFF";
        await SaveAsync(sevenCode, "7-seater");
        await notifier.SendBookingAsync((await bookings.FindByCodeAsync(sevenCode, CancellationToken.None))!, CancellationToken.None);
        Check(transport.SendCount(sevenCode, four.ChatId) == 0
            && seven.All(driver => transport.SendCount(sevenCode, driver.ChatId) == 1)
            && statuses.TryAccept(sevenCode, four) == BookingClaimResult.NotEligible,
            "Seven-seat dispatch and server acceptance both exclude four-seat cars");

        const string failedCode = "TX26102911112222";
        await SaveAsync(failedCode, "4-seater");
        transport.FailedChats.Add(four.ChatId);
        await notifier.SendBookingAsync((await bookings.FindByCodeAsync(failedCode, CancellationToken.None))!, CancellationToken.None);
        Check(statuses.GetDueSevenSeatDispatches().Any(item => item.Code == failedCode),
            "Failed primary delivery opens fallback immediately");
        transport.FailedChats.Clear();
        statuses.Cancel(failedCode);

        // A seven-seat operator receives one booking now, then gets a button on that message later.
        settings["SiteSettings:TelegramChatId"] = seven[0].ChatId;
        using var sharedNotifier = new TelegramNotifier(settings, drivers, statuses, bookings,
            NullLogger<TelegramNotifier>.Instance, client);
        const string sharedCode = "TX26102933334444";
        await SaveAsync(sharedCode, "4-seater");
        await sharedNotifier.SendBookingAsync((await bookings.FindByCodeAsync(sharedCode, CancellationToken.None))!, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));
        await sharedNotifier.SendSevenSeatFallbackAsync(statuses.GetDueSevenSeatDispatches()
            .Single(item => item.Code == sharedCode), CancellationToken.None);
        Check(transport.SendCount(sharedCode, seven[0].ChatId) == 1
            && transport.Calls.Any(call => call.Method == "editMessageReplyMarkup"
                && call.Body.GetProperty("chat_id").GetString() == seven[0].ChatId
                && call.Body.ToString().Contains(sharedCode, StringComparison.Ordinal)),
            "A shared operator and seven-seat driver chat reuses its original message");

        drivers.SetActive(four.Id, false);
        const string noFourCode = "TX26102955556666";
        await SaveAsync(noFourCode, "4-seater");
        var immediate = await sharedNotifier.SendBookingAsync(
            (await bookings.FindByCodeAsync(noFourCode, CancellationToken.None))!, CancellationToken.None);
        Check(immediate.DriversSent == 2 && !immediate.MoreDriversPending
            && statuses.TryAccept(noFourCode, seven[0]) == BookingClaimResult.Accepted,
            "With no active four-seat car, seven-seat drivers are notified and eligible immediately");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}

internal sealed class DispatchTestClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
    public void Advance(TimeSpan interval) => now += interval;
}

internal sealed class RecordingTelegramHandler : HttpMessageHandler
{
    public List<(string Method, JsonElement Body)> Calls { get; } = [];
    public HashSet<string> FailedChats { get; } = [];

    public int SendCount(string code, string chatId) => Calls.Count(call => call.Method == "sendMessage"
        && call.Body.GetProperty("chat_id").GetString() == chatId
        && call.Body.GetProperty("text").GetString()!.Contains(code, StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var body = json.RootElement.Clone();
        int id;
        lock (Calls)
        {
            Calls.Add((request.RequestUri!.Segments[^1], body));
            id = Calls.Count;
        }
        if (body.TryGetProperty("chat_id", out var chatId) && FailedChats.Contains(chatId.GetString()!))
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { ok = true, result = new { message_id = id } })
        };
    }
}
