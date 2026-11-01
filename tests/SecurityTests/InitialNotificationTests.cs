using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Telexi.Models;
using Telexi.Services;

internal static class InitialNotificationTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var directory = Path.Combine(root, "initial-outbox");
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = directory,
            ["SiteSettings:TelegramBotToken"] = "test-token", ["SiteSettings:TelegramChatId"] = "99999"
        }).Build();
        var clock = new DispatchTestClock(DateTimeOffset.UtcNow);
        var statuses = new EncryptedBookingStatusStore(settings, environment, clock);
        var bookings = new EncryptedBookingStore(settings, environment);
        var drivers = new EncryptedDriverStore(settings, environment);
        drivers.Add("Driver four", "12345", "0900000000", 4, "Sedan", "76A-11111");
        drivers.Add("Driver seven", "12346", "0900000001", 7, "SUV", "76A-22222");
        var four = drivers.GetAll().Single(item => item.SeatCount == 4);
        var seven = drivers.GetAll().Single(item => item.SeatCount == 7);
        using var transport = new RecordingTelegramHandler();
        using var client = new HttpClient(transport);
        TelegramNotifier Notifier() => new(settings, drivers, statuses, bookings, NullLogger<TelegramNotifier>.Instance, client);
        InitialBookingNotificationService Worker(TelegramNotifier notifier) =>
            new(bookings, notifier, NullLogger<InitialBookingNotificationService>.Instance);
        async Task<Booking> Save(string code, string seats = "4-seater", bool queued = true)
        {
            statuses.Register(code, seats, queueInitialNotification: queued);
            var booking = new Booking(code, "Test customer", "0901234567", "Test pickup", "Test destination",
                seats, null, clock.GetUtcNow(), null, null, null, null, false, false, false, null, null,
                QueueInitialNotification: queued);
            await bookings.SaveAsync(booking, CancellationToken.None);
            return booking;
        }
        async Task Restart()
        {
            statuses = new(settings, environment, clock);
            bookings = new(settings, environment);
            await bookings.RestoreSubmissionsAsync(new BookingSubmissionGuard(), CancellationToken.None);
            statuses.ReconcileInitialNotifications(bookings);
        }

        var beforeSend = await Save("TX261029OUTBOX001");
        var oldVersion = bookings.InitialNotificationVersion(beforeSend.Code);
        bookings.ScheduleInitialNotification(beforeSend.Code);
        bookings.CompleteInitialNotification(beforeSend.Code, oldVersion);
        Check(bookings.GetDueInitialNotifications().Contains(beforeSend.Code),
            "An older worker cannot remove a newly requeued notification");
        var orphanToken = statuses.Register("TX261029ORPHAN01", "4-seater", queueInitialNotification: true);
        await Save("TX261029LEGACY001", queued: false);
        await Restart();
        Check(statuses.GetStatus("TX261029ORPHAN01", orphanToken) is null,
            "Crash before booking commit removes the orphan status and never dispatches it");
        using (var notifier = Notifier())
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Worker(notifier).ProcessPendingAsync(CancellationToken.None)));
            Check(transport.SendCount(beforeSend.Code, four.ChatId) == 1 && transport.SendCount(beforeSend.Code, "99999") == 1,
                "Restart after booking commit recovers notification intent; concurrent workers send once per recipient");
            Check(transport.SendCount(beforeSend.Code, seven.ChatId) == 0
                && statuses.TryAccept(beforeSend.Code, seven) == BookingClaimResult.FourSeatPriority,
                "Queued initial dispatch preserves four-seat priority and blocks seven-seat acceptance");
            Check(transport.SendCount("TX261029LEGACY001", "99999") == 0,
                "Migration never replays historical bookings without an explicit outbox intent");
        }
        await Restart();
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        Check(transport.SendCount(beforeSend.Code, four.ChatId) == 1,
            "Successful recipient receipts survive restart and suppress repeat notifications");

        var interrupted = await Save("TX261029OUTBOX002", "7-seater");
        statuses.PrepareInitialNotification(interrupted.Code,
            [new(seven.ChatId, seven.Id, false), new("99999", null, true)], false);
        Check(statuses.BeginInitialNotification(interrupted.Code, seven.ChatId) is not null, "Recipient is persisted before network send");
        // Simulate a process stopping after the send began, before recording the API result.
        await Restart();
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        Check(transport.SendCount(interrupted.Code, seven.ChatId) == 0
            && transport.SendCount(interrupted.Code, "99999") == 1
            && statuses.GetDispatchesForAdmin([interrupted.Code])[interrupted.Code].InitialNotification?.NeedsReview == 1,
            "Unknown in-flight delivery is quarantined after restart; untouched recipients still receive the booking");
        Check(statuses.RetryInitialNotification(interrupted.Code), "Operator can explicitly requeue only recipients needing review");
        bookings.ScheduleInitialNotification(interrupted.Code);
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        Check(transport.SendCount(interrupted.Code, seven.ChatId) == 1 && transport.SendCount(interrupted.Code, "99999") == 1,
            "Manual recovery does not resend to confirmed successful recipients");

        var rejected = await Save("TX261029OUTBOX003", "7-seater");
        transport.FailedChats.Add(seven.ChatId);
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        transport.FailedChats.Clear();
        await Restart();
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        Check(transport.SendCount(rejected.Code, seven.ChatId) == 1
            && statuses.GetDispatchesForAdmin([rejected.Code])[rejected.Code].InitialNotification?.NeedsReview == 1,
            "Ambiguous 503 is not automatically repeated and is visible for operator review");

        var retry = await Save("TX261029OUTBOX004");
        statuses.PrepareInitialNotification(retry.Code, [new(four.ChatId, four.Id, false)], true);
        var attempt = statuses.BeginInitialNotification(retry.Code, four.ChatId)!;
        statuses.FinishInitialNotification(retry.Code, attempt, false, true, null);
        Check(statuses.BeginInitialNotification(retry.Code, four.ChatId) is null, "Safe retries use a persisted backoff");
        clock.Advance(TimeSpan.FromSeconds(6));
        await Restart();
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        Check(transport.SendCount(retry.Code, four.ChatId) == 1, "A known-unsent attempt retries after backoff across restart");

        var cancelled = await Save("TX261029OUTBOX005");
        var cancelledToken = statuses.Register("TX261029OUTBOX006", "7-seater", queueInitialNotification: true);
        var cancelBooking = cancelled with { Code = "TX261029OUTBOX006", ServiceType = "7-seater" };
        await bookings.SaveAsync(cancelBooking, CancellationToken.None);
        statuses.TryCancelByCustomer(cancelBooking.Code, cancelledToken);
        drivers.SetActive(four.Id, false);
        using (var notifier = Notifier()) await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
        Check(transport.SendCount(cancelBooking.Code, "99999") == 0 && transport.SendCount(cancelled.Code, four.ChatId) == 0,
            "Cancellation and a disabled driver prevent pending personal-data delivery");

        drivers.SetActive(four.Id, true);
        settings["SiteSettings:TelegramChatId"] = seven.ChatId;
        var shared = await Save("TX261030OUTBOX007");
        statuses.PrepareInitialNotification(shared.Code,
            [new(four.ChatId, four.Id, false), new(seven.ChatId, null, true)], true);
        statuses.BeginInitialNotification(shared.Code, seven.ChatId);
        await Restart();
        clock.Advance(TimeSpan.FromSeconds(31));
        using (var notifier = Notifier())
        {
            await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
            var pending = statuses.GetDueSevenSeatDispatches().Single(item => item.Code == shared.Code);
            await notifier.SendSevenSeatFallbackAsync(pending, CancellationToken.None);
            Check(transport.SendCount(shared.Code, seven.ChatId) == 0,
                "Seven-seat fallback cannot resend an uncertain initial message to a shared operator chat");
            statuses.RetryInitialNotification(shared.Code);
            bookings.ScheduleInitialNotification(shared.Code);
            await Worker(notifier).ProcessPendingAsync(CancellationToken.None);
            await notifier.SendSevenSeatFallbackAsync(statuses.GetDueSevenSeatDispatches().Single(item => item.Code == shared.Code),
                CancellationToken.None);
            Check(transport.SendCount(shared.Code, seven.ChatId) == 1
                && statuses.GetDriverMessages(shared.Code).Any(item => item.ChatId == seven.ChatId && item.HasAcceptButton),
                "After manual recovery, fallback adds the accept button to the shared message without a duplicate send");
        }

        // An incomplete append was never acknowledged; preserve its ciphertext for diagnosis and recover earlier commits.
        await File.AppendAllTextAsync(Path.Combine(directory, "bookings.jsonl.enc"), "unfinished-encrypted-tail");
        await Restart();
        Check(await bookings.FindByCodeAsync(beforeSend.Code, CancellationToken.None) is not null
            && Directory.EnumerateFiles(directory, "*.incomplete.enc").Count() == 1,
            "Restart preserves committed bookings and quarantines only an unterminated append");
        Check(!Directory.EnumerateFiles(directory, "*.enc", SearchOption.AllDirectories)
            .Any(path => File.ReadAllText(path).Contains("Test customer", StringComparison.Ordinal)),
            "Outbox receipts and booking data remain encrypted on disk");

        settings["AllowedHosts"] = "localhost";
        settings["Admin:PasswordHash"] = Convert.ToBase64String(new byte[16]) + ":" + Convert.ToBase64String(new byte[32]);
        ProductionConfiguration.Validate(settings);
        Console.WriteLine($"PASS Production runtime security gate accepts installed .NET {Environment.Version} and ASP.NET >= 10.0.14");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
