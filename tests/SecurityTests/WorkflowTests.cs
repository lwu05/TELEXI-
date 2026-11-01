using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Telexi.Controllers;
using Telexi.Models;
using Telexi.Services;

internal static class WorkflowTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = Path.Combine(root, "workflow"),
            ["SiteSettings:TelegramBotToken"] = "test-token", ["SiteSettings:TelegramChatId"] = "99999"
        }).Build();
        var clock = new DispatchTestClock(DateTimeOffset.UtcNow);
        var statuses = new EncryptedBookingStatusStore(settings, environment, clock);
        var bookings = new EncryptedBookingStore(settings, environment);
        var drivers = new EncryptedDriverStore(settings, environment);
        drivers.Add("Người giới thiệu", "22345", "0900000000", 4, "Sedan", "76A-11111");
        drivers.Add("Người chạy A", "22346", "0900000001", 7, "SUV", "76A-22222");
        drivers.Add("Người chạy B", "22347", "0900000002", 7, "MPV", "76A-33333");
        var source = drivers.GetAll()[0];
        var target = drivers.GetAll()[1];
        var other = drivers.GetAll()[2];
        using var handler = new RecordingTelegramHandler();
        using var client = new HttpClient(handler);
        using var notifier = new TelegramNotifier(settings, drivers, statuses, bookings,
            NullLogger<TelegramNotifier>.Instance, client);
        var controller = new BookingController(bookings, notifier, null!, null!, statuses, null!,
            NullLogger<BookingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        async Task<(Booking Booking, string Token)> SaveAsync(string service = "7-seater", DateTimeOffset? pickupTime = null)
        {
            var booking = new Booking(BookingCode.Create(clock.GetUtcNow()), "Khách kiểm thử", "0901234567",
                "Địa chỉ đón riêng", "Địa chỉ đến riêng", service, pickupTime, clock.GetUtcNow(),
                null, null, null, null, false, false, false, null, null);
            var token = statuses.Register(booking.Code, service, pickupTime);
            await bookings.SaveAsync(booking, CancellationToken.None);
            return (booking, token);
        }
        async Task CallbackAsync(DriverRecipient from, string data, string? messageChat = null)
        {
            var update = JsonSerializer.SerializeToElement(new
            {
                update_id = 1,
                callback_query = new
                {
                    id = Guid.NewGuid().ToString("N"), data,
                    from = new { id = long.Parse(from.ChatId) },
                    message = new { message_id = 100, chat = new { id = long.Parse(messageChat ?? from.ChatId), type = "private" } }
                }
            });
            await ProcessAsync(notifier, update);
        }

        await CallbackAsync(target, "avail:busy");
        Check(!drivers.GetAll().Single(item => item.Id == target.Id).Available
            && !new EncryptedDriverStore(settings, environment).GetAll().Single(item => item.Id == target.Id).Available,
            "Telegram busy button persists the driver's own availability");
        Check(JsonSerializer.Deserialize<DriverRecipient>(JsonSerializer.Serialize(source)
            .Replace(",\"Available\":true", "", StringComparison.Ordinal))!.Available,
            "Driver profiles saved before availability was added default to ready");
        await CallbackAsync(source, "avail:ready", target.ChatId);
        Check(!drivers.GetAll().Single(item => item.Id == target.Id).Available,
            "A forged sender and chat pair cannot change another driver's availability");
        var (booking, token) = await SaveAsync();
        await notifier.SendBookingAsync(booking, CancellationToken.None);
        Check(handler.SendCount(booking.Code, target.ChatId) == 0
            && handler.SendCount(booking.Code, other.ChatId) == 1
            && statuses.TryAccept(booking.Code, drivers.GetAll().Single(item => item.Id == target.Id)) == BookingClaimResult.DriverBusy,
            "Busy drivers receive no new booking notification");
        await CallbackAsync(target, "avail:ready");
        target = drivers.GetAll().Single(item => item.Id == target.Id);
        await CallbackAsync(source, "refmenu");
        var sourceMenu = handler.Calls.Last(call => call.Method == "editMessageText").Body;
        Check(!sourceMenu.ToString().Contains(booking.PhoneNumber, StringComparison.Ordinal)
            && !sourceMenu.ToString().Contains(booking.PickupLocation, StringComparison.Ordinal),
            "A four-seat referral menu reveals no customer phone or address");
        await CallbackAsync(source, "refs:" + booking.Code);
        await CallbackAsync(source, $"ref:{booking.Code}:{Guid.NewGuid():N}");
        Check(statuses.GetStatus(booking.Code, token)!.Referrals!.Count == 0,
            "An unregistered target cannot receive a referral invitation");
        await CallbackAsync(source, $"ref:{booking.Code}:{target.Id:N}");
        var referral = statuses.GetStatus(booking.Code, token)!.Referrals!.Single();
        Check(referral.InvitedAt is not null && referral.SourceDriverId == source.Id
            && referral.TargetDriverId == target.Id && statuses.GetStatus(booking.Code, token)!.Assignment is null,
            "A private referral invitation records both drivers without reserving the trip");
        var sentBefore = handler.SendCount(booking.Code, target.ChatId);
        await CallbackAsync(source, $"ref:{booking.Code}:{target.Id:N}");
        Check(handler.SendCount(booking.Code, target.ChatId) == sentBefore,
            "Repeated referral clicks do not repeat a delivered invitation");
        await CallbackAsync(other, $"take:{booking.Code}:{referral.Id:N}");
        await CallbackAsync(source, "accept:" + booking.Code);
        Check(statuses.GetStatus(booking.Code, token)!.Assignment is null,
            "Neither an unrelated invitee nor the four-seat introducer can accept the seven-seat referral");
        await CallbackAsync(target, $"take:{booking.Code}:{referral.Id:N}");
        var assigned = statuses.GetStatus(booking.Code, token)!.Assignment!;
        Check(assigned.DriverId == target.Id && assigned.ReferredByDriverId == source.Id
            && assigned.ReferralId == referral.Id,
            "The actual driver's acceptance stores referral attribution");
        await CallbackAsync(target, "avail:ready");
        var (nextBooking, nextToken) = await SaveAsync();
        await notifier.SendBookingAsync(nextBooking, CancellationToken.None);
        Check(statuses.GetBusyDriverIds().Contains(target.Id)
            && handler.SendCount(nextBooking.Code, target.ChatId) == 0
            && statuses.TryAccept(nextBooking.Code, target) == BookingClaimResult.DriverBusy,
            "Ready cannot override an active immediate trip or bypass the server reservation");

        await CallbackAsync(other, "pickup:" + booking.Code);
        await CallbackAsync(target, "finish:" + booking.Code);
        Check(statuses.GetStatus(booking.Code, token)!.Assignment!.PickedUpAt is null
            && statuses.GetStatus(booking.Code, token)!.Assignment!.CompletedAt is null,
            "Only the assigned driver can advance progress and completion requires pickup first");
        await CallbackAsync(target, "called:" + booking.Code);
        await CallbackAsync(target, "eta10:" + booking.Code);
        var response = (OkObjectResult)controller.Status(new BookingStatusRequest { Code = booking.Code, Token = token });
        var publicStatus = JsonSerializer.SerializeToElement(response.Value);
        Check(publicStatus.GetProperty("etaAt").GetDateTimeOffset() == clock.GetUtcNow().AddMinutes(10)
            && !publicStatus.GetProperty("canCancel").GetBoolean()
            && publicStatus.GetProperty("driver").GetProperty("name").GetString() == target.Name,
            "The customer sees the actual driver and ETA without permission to cancel an assigned trip");
        Check(controller.Status(new BookingStatusRequest { Code = booking.Code, Token = new string('x', 43) }) is NotFoundResult,
            "A wrong tracking token reveals no trip progress");
        Check(await controller.Cancel(new BookingStatusRequest { Code = booking.Code, Token = token }) is ConflictObjectResult,
            "The HTTP cancellation action rejects an already assigned trip");
        await CallbackAsync(target, "pickup:" + booking.Code);
        Check(BookingWorkflowRules.State(statuses.GetStatus(booking.Code, token)) == "ontrip"
            && statuses.TryRelease(booking.Code, target.Id, out _) == DispatchActionResult.InvalidState,
            "Pickup starts the trip and blocks releasing a customer already on board");
        await CallbackAsync(target, "avail:busy");
        await CallbackAsync(target, "finish:" + booking.Code);
        var finishCalls = handler.SendCount(booking.Code, "99999");
        await CallbackAsync(target, "finish:" + booking.Code);
        Check(BookingWorkflowRules.State(statuses.GetStatus(booking.Code, token)) == "completed"
            && !statuses.GetBusyDriverIds().Contains(target.Id)
            && !drivers.GetAll().Single(item => item.Id == target.Id).Available
            && handler.SendCount(booking.Code, "99999") == finishCalls,
            "Completion releases automatic reservation, preserves manual busy, and is idempotent");
        await CallbackAsync(target, "avail:ready");

        var (cancelBooking, cancelToken) = await SaveAsync("4-seater");
        await notifier.SendBookingAsync(cancelBooking, CancellationToken.None);
        Check(await controller.Cancel(new BookingStatusRequest { Code = cancelBooking.Code, Token = new string('x', 43) }) is NotFoundResult,
            "Cancelling requires the booking's tracking token");
        Check(await controller.Cancel(new BookingStatusRequest { Code = cancelBooking.Code, Token = cancelToken }) is OkObjectResult
            && statuses.TryAccept(cancelBooking.Code, source) == BookingClaimResult.Cancelled
            && !statuses.GetDueSevenSeatDispatches().Any(item => item.Code == cancelBooking.Code)
            && !statuses.GetDueAlerts(clock.GetUtcNow().AddMinutes(6), TimeSpan.FromMinutes(5)).Any(item => item.Code == cancelBooking.Code),
            "Customer cancellation persists, stops delayed dispatch and reminders, and rejects old accept buttons");
        var cancellationCalls = handler.SendCount(cancelBooking.Code, "99999");
        await controller.Cancel(new BookingStatusRequest { Code = cancelBooking.Code, Token = cancelToken });
        Check(handler.SendCount(cancelBooking.Code, "99999") == cancellationCalls,
            "Repeated customer cancellation does not repeat operator notifications");

        for (var index = 0; index < 8; index++)
        {
            var raceCode = BookingCode.Create(clock.GetUtcNow());
            var raceToken = statuses.Register(raceCode, "7-seater");
            BookingClaimResult claim = default;
            CustomerCancellationResult cancel = default;
            Parallel.Invoke(() => claim = statuses.TryAccept(raceCode, other),
                () => cancel = statuses.TryCancelByCustomer(raceCode, raceToken));
            Check((claim == BookingClaimResult.Accepted && cancel == CustomerCancellationResult.Assigned)
                || (claim == BookingClaimResult.Cancelled && cancel == CustomerCancellationResult.Cancelled),
                "A concurrent customer cancellation and driver claim have exactly one winner");
            if (claim == BookingClaimResult.Accepted)
            {
                statuses.TryProgress(raceCode, other.Id, DriverTripAction.PickedUp);
                statuses.TryProgress(raceCode, other.Id, DriverTripAction.Completed);
            }
        }
        Check(statuses.TryAccept(nextBooking.Code, other) == BookingClaimResult.Accepted
            && statuses.TryRelease(nextBooking.Code, other.Id, out _) == DispatchActionResult.Updated,
            "A different driver can release an unstarted trip for redispatch");
        var reassigning = statuses.GetStatus(nextBooking.Code, nextToken)!;
        Check(BookingWorkflowRules.MatchesFilter(reassigning, "reassigning", clock.GetUtcNow())
            && BookingWorkflowRules.MatchesFilter(reassigning, "attention", clock.GetUtcNow())
            && !BookingWorkflowRules.MatchesFilter(statuses.GetStatus(cancelBooking.Code, cancelToken), "attention", clock.GetUtcNow())
            && BookingWorkflowRules.MatchesFilter(statuses.GetStatus(booking.Code, token), "completed", clock.GetUtcNow()),
            "Admin filters separate attention, redispatch, completion and cancelled history");
        var statistics = statuses.GetDriverStatistics();
        Check(statistics.Single(item => item.DriverId == source.Id) is { Introduced: 1, Converted: 1 }
            && statistics.Single(item => item.DriverId == target.Id) is { Accepted: 1, Completed: 1 }
            && statistics.Single(item => item.DriverId == other.Id).Released == 1,
            "Admin statistics count introducers, actual acceptances, completions and releases separately");
        Check(new BookingHistorySearch("nguoi gioi thieu").Matches(booking, assigned, target.PhoneNumber,
            statuses.GetStatus(booking.Code, token)), "Admin search finds the introducer of a completed trip");
        var reloaded = new EncryptedBookingStatusStore(settings, environment, clock);
        Check(reloaded.GetStatus(booking.Code, token)!.Assignment is { CompletedAt: not null, ReferredByDriverId: not null }
            && reloaded.GetStatus(cancelBooking.Code, cancelToken)!.CancelledAt is not null,
            "Referral, ETA, trip milestones and customer cancellation survive restart");
        Check(handler.Calls.Where(call => call.Body.TryGetProperty("reply_markup", out var markup)
                && markup.ValueKind == JsonValueKind.Object)
            .SelectMany(call => call.Body.GetProperty("reply_markup").GetProperty("inline_keyboard").EnumerateArray())
            .SelectMany(row => row.EnumerateArray()).All(button => Encoding.UTF8.GetByteCount(button.GetProperty("callback_data").GetString()!) <= 64),
            "Every generated Telegram callback stays within the platform size limit");
        var (scheduled, _) = await SaveAsync(pickupTime: clock.GetUtcNow().AddHours(3));
        target = drivers.GetAll().Single(item => item.Id == target.Id);
        Check(statuses.TryAccept(scheduled.Code, target) == BookingClaimResult.Accepted
            && !statuses.GetBusyDriverIds().Contains(target.Id), "A future scheduled trip does not reserve the car hours early");
        clock.Advance(TimeSpan.FromHours(2.5));
        Check(statuses.GetBusyDriverIds().Contains(target.Id), "A scheduled trip reserves the driver thirty minutes before pickup");
        var (generalBooking, generalToken) = await SaveAsync();
        var generalReferral = statuses.TryCreateReferral(generalBooking.Code, source, other).Referral!;
        statuses.MarkReferralInvited(generalBooking.Code, generalReferral.Id);
        Check(statuses.TryAccept(generalBooking.Code, other) == BookingClaimResult.Accepted
            && statuses.GetStatus(generalBooking.Code, generalToken)!.Assignment!.ReferredByDriverId == source.Id,
            "Acceptance through the ordinary button still attributes a delivered referral to the actual driver");
        statuses.TryProgress(generalBooking.Code, other.Id, DriverTripAction.PickedUp);
        statuses.TryProgress(generalBooking.Code, other.Id, DriverTripAction.Completed);
        Check(statuses.TryAccept(generalBooking.Code, other) == BookingClaimResult.Completed
            && !statuses.GetDueAlerts(clock.GetUtcNow().AddMinutes(6), TimeSpan.FromMinutes(5))
                .Any(item => item.Code == generalBooking.Code),
            "A completed trip cannot be reopened or escalated as an uncalled customer");
        var firstRaceCode = BookingCode.Create(clock.GetUtcNow());
        statuses.Register(firstRaceCode, "4-seater");
        var secondRaceCode = BookingCode.Create(clock.GetUtcNow());
        statuses.Register(secondRaceCode, "4-seater");
        BookingClaimResult firstClaim = default, secondClaim = default;
        Parallel.Invoke(() => firstClaim = statuses.TryAccept(firstRaceCode, source),
            () => secondClaim = statuses.TryAccept(secondRaceCode, source));
        Check(new[] { firstClaim, secondClaim }.Count(result => result == BookingClaimResult.Accepted) == 1
            && new[] { firstClaim, secondClaim }.Count(result => result == BookingClaimResult.DriverBusy) == 1,
            "A driver cannot win two immediate trips concurrently");
    }

    private static async Task ProcessAsync(TelegramNotifier notifier, JsonElement update)
    {
        var method = typeof(TelegramNotifier).GetMethod("ProcessUpdateAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(notifier, [update, CancellationToken.None])!;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
