using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Telexi.Models;
using Telexi.Services;

var verifier = new VerifiedMapPoint(new EphemeralDataProtectionProvider());
var location = new MapLocation("Đường Quang Trung, Quảng Ngãi", 15.1205, 108.7923);
var proof = verifier.Issue(location);
var point = new MapPointRequest { Lat = location.Lat, Lng = location.Lng, Proof = proof };

Check(verifier.IsValid(point, location.Display), "A verified location should be accepted");
Check(!verifier.IsValid(point, "Một địa chỉ khác"), "A changed address must invalidate the proof");
Check(!verifier.IsValid(new MapPointRequest { Lat = 15.2, Lng = location.Lng, Proof = proof },
    location.Display), "Changed coordinates must invalidate the proof");
Check(!verifier.IsValid(new MapPointRequest { Lat = location.Lat, Lng = location.Lng,
    Proof = proof[..^1] + (proof[^1] == 'A' ? 'B' : 'A') }, location.Display),
    "A modified proof must be rejected");
Check(!verifier.IsValid(new MapPointRequest { Lat = location.Lat, Lng = location.Lng, Proof = "garbage" },
    location.Display), "Malformed proof input must be rejected safely");
Check(!InputRules.ValidSingleLine("Tên\u2028Giả mạo", 2, 100),
    "Unicode line separators must be rejected in Telegram fields");
Check(proof.Length < 700, "Two map proofs should fit the route request limit");
var decomposed = location.Display.Normalize(System.Text.NormalizationForm.FormD);
var normalizedProof = verifier.Issue(location with { Display = decomposed });
Check(InputRules.Clean(decomposed) == location.Display && verifier.IsValid(new MapPointRequest
    { Lat = location.Lat, Lng = location.Lng, Proof = normalizedProof }, decomposed),
    "Vietnamese decomposed text normalizes to NFC without invalidating verified coordinates");

var newCode = BookingCode.Create(new DateTimeOffset(2026, 10, 28, 12, 0, 0, TimeSpan.Zero));
Check(newCode.Length == 16 && newCode.StartsWith("TX261028", StringComparison.Ordinal)
    && BookingCode.IsValid(newCode), "New booking codes should be short and valid for Telegram callbacks");
Check(BookingCode.IsValid("TX20261028ABCDEF123456"), "Existing booking codes should remain valid");
Check(!BookingCode.IsValid("TX261028<script>"), "Unexpected callback codes should be rejected");
var newStatusRequest = new BookingStatusRequest { Code = newCode, Token = new string('x', 43) };
Check(Validator.TryValidateObject(newStatusRequest, new ValidationContext(newStatusRequest), [], true),
    "Status lookup accepts new 16-character booking codes");

var testRoot = Path.Combine(Path.GetTempPath(), "telexi-dispatch-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
try
{
    var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Security:DataKey"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)),
        ["Security:DataDirectory"] = Path.Combine(testRoot, "private")
    }).Build();
    var environment = new TestWebEnvironment(testRoot);
    await StorageAuditTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    await TelegramTransportTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    await TelegramResilienceTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    await SubmissionTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    await InitialNotificationTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    ScheduledBookingTests.Run(testRoot, settings["Security:DataKey"]!, environment);
    await DispatchTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    await WorkflowTests.RunAsync(testRoot, settings["Security:DataKey"]!, environment);
    var statuses = new EncryptedBookingStatusStore(settings, environment);
    const string code = "TX20261028ABCDEF123456";
    var statusToken = statuses.Register(code, "7-seater");
    var driverMessage = new TelegramBookingMessage("12346", 42);
    Check(!statuses.SetDriverMessages(code, [driverMessage]),
        "Telegram buttons are tracked while the booking is still pending");
    Check(statuses.GetStatus(code, statusToken) is { Assignment: null }, "A new booking is pending");
    Check(statuses.GetStatus(code, new string('x', 43)) is null, "A wrong status token reveals nothing");

    var smallCar = new DriverRecipient(Guid.NewGuid(), "Xe nhỏ", "12345", true,
        "0900000000", 4, "Sedan", "76A-11111");
    Check(statuses.TryAccept(code, smallCar) == BookingClaimResult.NotEligible,
        "A four-seat car cannot accept a seven-seat booking");
    var first = new DriverRecipient(Guid.NewGuid(), "Tài xế A", "12346", true,
        "0900000001", 7, "SUV", "76A-22222");
    var second = new DriverRecipient(Guid.NewGuid(), "Tài xế B", "12347", true,
        "0900000002", 7, "MPV", "76A-33333");
    var results = new BookingClaimResult[2];
    Parallel.Invoke(
        () => results[0] = statuses.TryAccept(code, first),
        () => results[1] = statuses.TryAccept(code, second));
    Check(results.Count(result => result == BookingClaimResult.Accepted) == 1,
        "Only one driver wins concurrent acceptance");
    Check(results.Count(result => result == BookingClaimResult.AlreadyTaken) == 1,
        "The other driver sees an already accepted booking");

    var reloaded = new EncryptedBookingStatusStore(settings, environment);
    var assignment = reloaded.GetStatus(code, statusToken)?.Assignment;
    Check(assignment is not null && assignment.LicensePlate is "76A-22222" or "76A-33333",
        "The accepted driver's details survive a restart");
    Check(assignment?.PhoneNumber is "0900000001" or "0900000002"
        && reloaded.GetDriverMessages(code).Single() == driverMessage,
        "Driver phone and Telegram button references survive a restart");
    var winner = assignment!.DriverId == first.Id ? first : second;
    var replacement = winner.Id == first.Id ? second : first;
    Check(statuses.TryMarkContacted(code, replacement.Id) == DispatchActionResult.NotYours,
        "Another driver cannot report a customer call");
    Check(statuses.TryMarkContacted(code, winner.Id) == DispatchActionResult.Updated
        && statuses.TryMarkContacted(code, winner.Id) == DispatchActionResult.AlreadyDone,
        "The assigned driver can report a call once");
    Check(!statuses.GetDueAlerts(DateTimeOffset.UtcNow.AddMinutes(6), TimeSpan.FromMinutes(5))
        .Any(alert => alert.Code == code), "A reported call suppresses the five-minute reminder");
    Check(statuses.TryRelease(code, replacement.Id, out _) == DispatchActionResult.NotYours,
        "Another driver cannot release the booking");
    Check(statuses.TryRelease(code, winner.Id, out var released) == DispatchActionResult.Updated
        && released?.ReleasedAt is not null,
        "The assigned driver can release a booking");
    Check(statuses.TryAccept(code, winner) == BookingClaimResult.NotEligible,
        "A driver who released the booking cannot reclaim it");
    var waitingAlert = statuses.GetDueAlerts(DateTimeOffset.UtcNow.AddMinutes(6), TimeSpan.FromMinutes(5))
        .Single(alert => alert.Code == code);
    Check(waitingAlert.Kind == DispatchAlertKind.NoDriver
        && statuses.TryMarkEscalated(waitingAlert, DateTimeOffset.UtcNow.AddMinutes(6), TimeSpan.FromMinutes(5))
        && !statuses.TryMarkEscalated(waitingAlert, DateTimeOffset.UtcNow.AddMinutes(6), TimeSpan.FromMinutes(5)),
        "A waiting alert is marked only once");
    Check(statuses.TryAccept(code, replacement) == BookingClaimResult.Accepted,
        "Another eligible driver can accept the released booking");
    Check(statuses.SetDriverMessages(code, [new TelegramBookingMessage("12347", 44)])
        && statuses.GetDriverMessages(code).Count == 2,
        "Redispatch retains both sets of Telegram message references");
    var callAlert = statuses.GetDueAlerts(DateTimeOffset.UtcNow.AddMinutes(6), TimeSpan.FromMinutes(5))
        .Single(alert => alert.Code == code);
    Check(callAlert.Kind == DispatchAlertKind.NoContact
        && statuses.GetStatus(code, statusToken)?.PreviousAssignments.Single().DriverId == winner.Id,
        "Reassignment resets escalation and retains the released driver");
    var dispatchReloaded = new EncryptedBookingStatusStore(settings, environment);
    Check(dispatchReloaded.GetStatus(code, statusToken)?.Assignment?.DriverId == replacement.Id
        && dispatchReloaded.GetStatus(code, statusToken)?.PreviousAssignments.Count == 1,
        "Dispatch history survives restart");
    statuses.TryProgress(code, replacement.Id, DriverTripAction.PickedUp);
    statuses.TryProgress(code, replacement.Id, DriverTripAction.Completed);

    var bookings = new EncryptedBookingStore(settings, environment);
    for (var index = 0; index < 23; index++)
    {
        var item = new Booking($"TX20261028{index:000000000000}", "Khách thử nghiệm", "0901234567",
            "Điểm đón", "Điểm đến", "4-seater", null, DateTimeOffset.UtcNow,
            12.5m, 20, null, null, index == 22, false, false, null, null,
            index == 22 ? DateTimeOffset.UtcNow.AddHours(4) : null,
            index == 22 ? 13.75m : null, index == 22 ? 22 : null);
        await bookings.SaveAsync(item, CancellationToken.None);
    }
    const string acceptedBookingCode = "TX20261028000000000022";
    statuses.Register(acceptedBookingCode, "4-seater");
    Check(statuses.TryAccept(acceptedBookingCode, first) == BookingClaimResult.Accepted,
        "A saved booking can be accepted for history statistics");
    Check(statuses.SetDriverMessages(acceptedBookingCode, [new TelegramBookingMessage("12346", 43)]),
        "Late Telegram delivery still detects an already accepted booking");
    var acceptedCodes = statuses.GetAcceptedCodesForAdmin();
    var firstPage = await bookings.ReadHistoryAsync(1, 20, acceptedCodes, CancellationToken.None);
    var lastPage = await bookings.ReadHistoryAsync(2, 20, acceptedCodes, CancellationToken.None);
    var oldestPage = await bookings.ReadHistoryAsync(1, 20, acceptedCodes, CancellationToken.None,
        oldestFirst: true);
    Check(firstPage.Items.Count == 20 && firstPage.HasMore
        && firstPage.Items[0].Code.EndsWith("000000000022", StringComparison.Ordinal),
        "Booking history returns newest orders first with a next page");
    Check(oldestPage.Items[0].Code.EndsWith("000000000000", StringComparison.Ordinal)
        && oldestPage.MatchingCount == 23 && oldestPage.HasMore,
        "Booking history sorts oldest first before pagination");
    Check(lastPage.Items.Count == 3 && !lastPage.HasMore,
        "Booking history returns the final page without duplicates");
    var assignmentsForSearch = statuses.GetAllAssignmentsForAdmin();
    var driverSearch = new BookingHistorySearch(first.Name);
    var filtered = await bookings.ReadHistoryAsync(1, 20, acceptedCodes, CancellationToken.None,
        booking => driverSearch.Matches(booking, assignmentsForSearch.GetValueOrDefault(booking.Code),
            booking.Code == acceptedBookingCode ? first.PhoneNumber : null));
    Check(filtered.MatchingCount == 1 && filtered.Items.Single().Code == acceptedBookingCode
        && filtered.Summary.TotalCount == 23,
        "Driver search covers all bookings while statistics remain global");
    Check(new BookingHistorySearch("khach thu nghiem").Matches(firstPage.Items[0], null, null)
        && new BookingHistorySearch("diem don").Matches(firstPage.Items[0], null, null)
        && new BookingHistorySearch("0901234567").Matches(firstPage.Items[0], null, null),
        "Search finds customer, address and phone without Vietnamese accents");
    Check(firstPage.Summary.TotalCount == 23 && firstPage.Summary.AcceptedCount == 1
        && firstPage.Summary.RoundTripCount == 1
        && firstPage.Summary.DistanceCount == 23 && firstPage.Summary.TotalDistanceKm == 301.25m
        && lastPage.Summary == firstPage.Summary,
        "History statistics cover all orders, not only the visible page");
    var legacyJson = JsonSerializer.Serialize(lastPage.Items[0])
        .Replace(",\"ReturnTime\":null", string.Empty, StringComparison.Ordinal)
        .Replace(",\"ReturnDistanceKm\":null", string.Empty, StringComparison.Ordinal)
        .Replace(",\"ReturnDurationMinutes\":null", string.Empty, StringComparison.Ordinal);
    Check(!legacyJson.Contains("ReturnDistanceKm", StringComparison.Ordinal)
        && JsonSerializer.Deserialize<Booking>(legacyJson) is { ReturnTime: null, ReturnDistanceKm: null },
        "Bookings saved before return time was added remain readable");
    Check((await bookings.FindByCodeAsync(acceptedBookingCode, CancellationToken.None)) is
        { IsRoundTrip: true, ReturnTime: not null, ReturnDistanceKm: 13.75m } storedRoundTrip
        && storedRoundTrip.TotalDistanceKm == 26.25m,
        "Outbound and return distances survive encrypted storage and add to total km");
    Check((firstPage.Items[0] with { ReturnDistanceKm = null }).TotalDistanceKm is null,
        "A round trip without a return route does not invent total km");
    Check((await bookings.FindByCodeAsync(lastPage.Items[^1].Code, CancellationToken.None))?.PhoneNumber
        == "0901234567", "Driver callback can retrieve the saved customer phone");
    Check(!File.ReadAllText(Path.Combine(testRoot, "private", "bookings.jsonl.enc"))
        .Contains("0901234567", StringComparison.Ordinal), "Booking history stays encrypted on disk");
    Check(reloaded.GetAssignmentsForAdmin([code]).TryGetValue(code, out var adminAssignment)
        && adminAssignment?.DriverId == assignment!.DriverId,
        "Admin history reads the persisted driver assignment");
}
finally
{
    var resolved = Path.GetFullPath(testRoot);
    var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)
        + Path.DirectorySeparatorChar;
    if (!resolved.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
        || !Path.GetFileName(resolved).StartsWith("telexi-dispatch-", StringComparison.Ordinal))
        throw new InvalidOperationException("Unexpected test directory.");
    Directory.Delete(resolved, recursive: true);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}

sealed class TestWebEnvironment(string root) : IWebHostEnvironment
{
    public string EnvironmentName { get; set; } = "Development";
    public string ApplicationName { get; set; } = "Telexi";
    public string WebRootPath { get; set; } = Path.Combine(root, "wwwroot");
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string ContentRootPath { get; set; } = root;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}
