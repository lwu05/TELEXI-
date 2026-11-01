using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Telexi.Models;
using Telexi.Services;

internal static class StorageAuditTests
{
    public static async Task RunAsync(string root, string key, IWebHostEnvironment environment)
    {
        var directory = Path.Combine(root, "storage-audit");
        Directory.CreateDirectory(directory);
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Security:DataKey"] = key, ["Security:DataDirectory"] = directory
        }).Build();
        using (var lease = new DataDirectoryLease(directory))
        {
            var rejected = false;
            try { using var second = new DataDirectoryLease(directory); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "A second process cannot acquire the same data directory lease");
        }
        using (var reopened = new DataDirectoryLease(directory)) { }
        settings["Security:DataDirectory"] = Path.Combine(root, "wwwroot", "private");
        var publicRejected = false;
        try { PrivateDataDirectory.Resolve(settings, environment); }
        catch (InvalidOperationException) { publicRejected = true; }
        Check(publicRejected, "Private storage is rejected inside wwwroot before keys are created");
        settings["Security:DataDirectory"] = directory;

        const string code = "TX261029LEGACY01", removedCode = "TX261029LEGACY02";
        var token = new string('a', 43);
        object Legacy(string bookingCode) => new { Code = bookingCode,
            TokenHash = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token))),
            ServiceType = "7-seater", CreatedAt = DateTimeOffset.UtcNow, Assignment = (object?)null };
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            [code] = Legacy(code), [removedCode] = Legacy(removedCode)
        });
        var data = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0, 12));
        using (var aes = new AesGcm(Convert.FromBase64String(key), 16))
            aes.Encrypt(data.AsSpan(0, 12), plain, data.AsSpan(28), data.AsSpan(12, 16));
        var legacyPath = Path.Combine(directory, "booking-statuses.json.enc");
        File.WriteAllBytes(legacyPath, data);
        var statuses = new EncryptedBookingStatusStore(settings, environment);
        var drivers = Enumerable.Range(0, 32).Select(index => new DriverRecipient(Guid.NewGuid(), "Tài xế thử",
            (10000 + index).ToString(), true, "0901234567", 7, "Xe thử", "76A-12345")).ToArray();
        var claims = await Task.WhenAll(drivers.Select(driver => Task.Run(() => statuses.TryAccept(code, driver))));
        Check(claims.Count(result => result == BookingClaimResult.Accepted) == 1
            && claims.Count(result => result == BookingClaimResult.AlreadyTaken) == 31,
            "Thirty-two simultaneous driver claims produce exactly one persisted winner");
        statuses.Cancel(removedCode);
        var reloaded = new EncryptedBookingStatusStore(settings, environment);
        Check(reloaded.GetStatus(code, token)?.Assignment is not null && reloaded.GetStatus(removedCode, token) is null
            && File.ReadAllBytes(legacyPath).SequenceEqual(data),
            "Legacy state loads; changed and deleted records survive restart without rewriting the old snapshot");
        var recordPath = Path.Combine(directory, "booking-statuses",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))) + ".enc");
        var encrypted = File.ReadAllBytes(recordPath);
        Check(!Encoding.UTF8.GetString(encrypted).Contains("0901234567", StringComparison.Ordinal),
            "New per-booking status records contain no plaintext driver phone");
        encrypted[^1] ^= 1;
        File.WriteAllBytes(recordPath, encrypted);
        var tamperRejected = false;
        try { _ = new EncryptedBookingStatusStore(settings, environment); }
        catch (CryptographicException) { tamperRejected = true; }
        Check(tamperRejected, "Tampered status records fail closed instead of losing assignment ownership");

        var bookings = new EncryptedBookingStore(settings, environment);
        Booking Make(int index) => new($"TX261029{index:00000000}", "Khách thử", "0901234567",
            "Điểm đón", "Điểm đến", "4-seater", null, DateTimeOffset.UtcNow,
            12m, 20, null, null, false, false, false, null, null);
        await bookings.SaveAsync(Make(0), CancellationToken.None);
        using var entered = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var scan = Task.Run(() => bookings.ReadHistoryAsync(1, 20, new HashSet<string>(), CancellationToken.None,
            booking => { entered.Set(); resume.Wait(TimeSpan.FromSeconds(5)); return true; }));
        Check(entered.Wait(TimeSpan.FromSeconds(5)), "Admin history scan started");
        try
        {
            await bookings.SaveAsync(Make(1), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
            Check(true, "A paused admin history scan does not block saving a customer's booking");
        }
        finally { resume.Set(); }
        Check((await scan).Summary.TotalCount == 1,
            "A history scan excludes records appended halfway through");
        await Task.WhenAll(Enumerable.Range(2, 64).Select(index => bookings.SaveAsync(Make(index), CancellationToken.None)));
        var freshStore = new EncryptedBookingStore(settings, environment);
        var found = await Task.WhenAll(Enumerable.Range(0, 66).Select(index => freshStore.FindByCodeAsync(Make(index).Code, CancellationToken.None)));
        Check(found.All(item => item is not null) && found.Select(item => item!.Code).Distinct().Count() == 66,
            "Concurrent encrypted appends remain readable and indexable after restart");
        File.AppendAllText(Path.Combine(directory, "bookings.jsonl.enc"), "incomplete-tail");
        var damagedRejected = false;
        try { await freshStore.ReadHistoryAsync(1, 20, new HashSet<string>(), CancellationToken.None); }
        catch (InvalidDataException) { damagedRejected = true; }
        Check(damagedRejected, "Incomplete booking writes are detected, never silently ignored");

        var clock = new DispatchTestClock(DateTimeOffset.UtcNow);
        var guard = new BookingSubmissionGuard(clock);
        var id = Guid.NewGuid();
        var starts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => guard.Start(id, "payload-a"))));
        Check(starts.Count(item => item.Accepted) == 1, "Concurrent duplicate submissions enter creation exactly once");
        guard.Complete(id, code, token);
        Check(guard.Start(id, "payload-a").ExistingStatusToken == token
            && guard.Start(id, "payload-b").ExistingStatusToken is null,
            "Reusing a request ID with a different payload cannot disclose a tracking token");
        clock.Advance(TimeSpan.FromHours(25));
        Check(guard.Start(id, "payload-a").Accepted, "Expired submission entries are cleaned even at low traffic");
        for (var i = 0; i < 10_000; i++) guard.Start(Guid.NewGuid());
        Check(!guard.Start(Guid.NewGuid()).Accepted, "Submission memory has a fixed maximum during a burst");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }
}
