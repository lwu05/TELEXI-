using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Telexi.Models;

namespace Telexi.Services;

public sealed class EncryptedBookingStore
{
    private readonly byte[] _key;
    private readonly string _path;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _indexLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (long Offset, int Length)> _index = new(StringComparer.Ordinal);
    private volatile bool _indexLoaded;
    private readonly ConcurrentDictionary<string, (DateTimeOffset DueAt, long Version)> _initialNotifications = new(StringComparer.Ordinal);
    private long _notificationVersion;

    public IReadOnlyList<string> GetDueInitialNotifications(int limit = 32) => _initialNotifications
        .Where(item => item.Value.DueAt <= DateTimeOffset.UtcNow).OrderBy(item => item.Value.DueAt)
        .Take(limit).Select(item => item.Key).ToArray();

    public void ScheduleInitialNotification(string code, TimeSpan delay = default) =>
        _initialNotifications[code] = (DateTimeOffset.UtcNow + delay, Interlocked.Increment(ref _notificationVersion));

    public long InitialNotificationVersion(string code) => _initialNotifications.TryGetValue(code, out var item) ? item.Version : 0;

    public void CompleteInitialNotification(string code, long version)
    {
        if (_initialNotifications.TryGetValue(code, out var item) && item.Version == version)
            _initialNotifications.TryRemove(new KeyValuePair<string, (DateTimeOffset DueAt, long Version)>(code, item));
    }

    internal bool ContainsCommittedCode(string code) => _index.ContainsKey(code);

    public EncryptedBookingStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var encodedKey = configuration["Security:DataKey"];
        if (string.IsNullOrWhiteSpace(encodedKey))
            throw new InvalidOperationException("Security:DataKey is required. See README.md.");

        try { _key = Convert.FromBase64String(encodedKey); }
        catch (FormatException ex) { throw new InvalidOperationException("Security:DataKey must be base64.", ex); }
        if (_key.Length != 32)
            throw new InvalidOperationException("Security:DataKey must contain exactly 32 random bytes.");

        var directory = PrivateDataDirectory.Resolve(configuration, environment);
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "bookings.jsonl.enc");
    }

    public async Task SaveAsync(Booking booking, CancellationToken cancellationToken)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(booking);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(_key, tag.Length);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }

        var packed = new byte[nonce.Length + tag.Length + ciphertext.Length];
        nonce.CopyTo(packed, 0);
        tag.CopyTo(packed, nonce.Length);
        ciphertext.CopyTo(packed, nonce.Length + tag.Length);
        var line = Convert.ToBase64String(packed) + Environment.NewLine;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            using var stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read,
                4096, FileOptions.Asynchronous);
            var offset = stream.Seek(0, SeekOrigin.End);
            var bytes = Encoding.ASCII.GetBytes(line);
            try
            {
                await stream.WriteAsync(bytes, cancellationToken);
                stream.Flush(flushToDisk: true);
            }
            catch
            {
                stream.SetLength(offset);
                stream.Flush(flushToDisk: true);
                throw;
            }
            _index[booking.Code] = (offset, bytes.Length);
            // The intent is part of the same encrypted, flushed record as the booking.
            if (booking.QueueInitialNotification) ScheduleInitialNotification(booking.Code);
        }
        finally { _writeLock.Release(); }
    }

    // Rebuild deduplication before accepting requests. No additional plaintext store is needed.
    public async Task RestoreSubmissionsAsync(BookingSubmissionGuard submissions, CancellationToken cancellationToken)
    {
        await RecoverUncommittedTailAsync(cancellationToken);
        await _indexLock.WaitAsync(cancellationToken);
        try
        {
            await foreach (var record in ReadSnapshotAsync(cancellationToken))
            {
                var booking = Decrypt(record.Line);
                _index.TryAdd(booking.Code, (record.Offset, record.Length));
                if (booking.Submission is { } receipt) submissions.Restore(booking.Code, receipt);
                if (booking.QueueInitialNotification) ScheduleInitialNotification(booking.Code);
            }
            _indexLoaded = true;
        }
        finally { _indexLock.Release(); }
    }

    private async Task RecoverUncommittedTailAsync(CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(_path)) return;
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            if (stream.Length == 0) return;
            stream.Position = stream.Length - 1;
            if (stream.ReadByte() == '\n') return;
            // Only an unterminated final append is recoverable. Complete corrupt records still fail closed.
            var length = (int)Math.Min(stream.Length, 32 * 1024 + 1);
            var tail = new byte[length];
            stream.Position = stream.Length - length;
            stream.ReadExactly(tail);
            var end = Array.LastIndexOf(tail, (byte)'\n');
            if (end < 0 && stream.Length > 32 * 1024)
                throw new InvalidDataException("Booking data is damaged.");
            var uncommitted = tail.AsSpan(end + 1);
            var recoveryPath = _path + "." + Guid.NewGuid().ToString("N") + ".incomplete.enc";
            using (var backup = new FileStream(recoveryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                backup.Write(uncommitted);
                backup.Flush(flushToDisk: true);
            }
            stream.SetLength(stream.Length - uncommitted.Length);
            stream.Flush(flushToDisk: true);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<Booking?> FindByCodeAsync(string code, CancellationToken cancellationToken)
    {
        if (!_index.ContainsKey(code) && !_indexLoaded)
        {
            await _indexLock.WaitAsync(cancellationToken);
            try
            {
                if (!_indexLoaded)
                {
                    await foreach (var record in ReadSnapshotAsync(cancellationToken))
                        _index.TryAdd(Decrypt(record.Line).Code, (record.Offset, record.Length));
                    _indexLoaded = true;
                }
            }
            finally { _indexLock.Release(); }
        }
        if (!_index.TryGetValue(code, out var location)) return null;
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
            4096, FileOptions.Asynchronous | FileOptions.RandomAccess);
        stream.Position = location.Offset;
        var bytes = new byte[location.Length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        var booking = Decrypt(Encoding.ASCII.GetString(bytes).TrimEnd('\r', '\n'));
        if (booking.Code != code) throw new InvalidDataException("Booking data is damaged.");
        return booking;
    }

    public async Task<BookingHistoryPage> ReadHistoryAsync(int page, int pageSize,
        IReadOnlySet<string> acceptedCodes, CancellationToken cancellationToken,
        Func<Booking, bool>? matches = null, bool oldestFirst = false)
    {
        if (page is < 1 or > 100 || pageSize is < 1 or > 50)
            throw new ArgumentOutOfRangeException(nameof(page));

        var skip = (page - 1) * pageSize;
        var limit = skip + pageSize;
        var selected = new PriorityQueue<(Booking Booking, long Sequence), (long Ticks, long Sequence)>();
        long sequence = 0;
        var matchingCount = 0;
        var totalCount = 0;
        var acceptedCount = 0;
        var roundTripCount = 0;
        var distanceCount = 0;
        decimal totalDistanceKm = 0;
        await foreach (var record in ReadSnapshotAsync(cancellationToken))
        {
            var booking = Decrypt(record.Line);
            totalCount++;
            if (acceptedCodes.Contains(booking.Code)) acceptedCount++;
            if (booking.IsRoundTrip) roundTripCount++;
            if (booking.TotalDistanceKm is { } distance)
            {
                distanceCount++;
                totalDistanceKm += distance;
            }
            if (matches is null || matches(booking))
            {
                matchingCount++;
                var ticks = booking.CreatedAt.UtcTicks;
                selected.Enqueue((booking, sequence), oldestFirst ? (-ticks, -sequence) : (ticks, sequence));
                if (selected.Count > limit) selected.Dequeue();
            }
            sequence++;
        }

        var ordered = oldestFirst
            ? selected.UnorderedItems.Select(item => item.Element)
                .OrderBy(item => item.Booking.CreatedAt).ThenBy(item => item.Sequence)
            : selected.UnorderedItems.Select(item => item.Element)
                .OrderByDescending(item => item.Booking.CreatedAt).ThenByDescending(item => item.Sequence);
        return new BookingHistoryPage(ordered.Skip(skip).Select(item => item.Booking).ToArray(),
            matchingCount > limit, matchingCount,
            new BookingHistorySummary(totalCount, acceptedCount, roundTripCount,
                distanceCount, totalDistanceKm));
    }

    // Capture a committed byte boundary briefly; admin scans never hold the booking write lock.
    private async IAsyncEnumerable<(string Line, long Offset, int Length)> ReadSnapshotAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        FileStream? stream = null;
        long remaining = 0;
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            if (File.Exists(_path))
            {
                stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                remaining = stream.Length;
            }
        }
        finally { _writeLock.Release(); }
        if (stream is null) yield break;
        using (stream)
        {
            var buffer = new byte[16 * 1024];
            var line = new StringBuilder();
            long offset = 0;
            while (remaining > 0)
            {
                var count = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken);
                if (count == 0) throw new InvalidDataException("Booking data is incomplete.");
                remaining -= count;
                for (var i = 0; i < count; i++)
                {
                    if (buffer[i] == (byte)'\n')
                    {
                        var length = line.Length + 1;
                        yield return (line.ToString().TrimEnd('\r'), offset, length);
                        offset += length;
                        line.Clear();
                    }
                    else
                    {
                        line.Append((char)buffer[i]);
                        if (line.Length > 32 * 1024) throw new InvalidDataException("Booking record is too large.");
                    }
                }
            }
            if (line.Length != 0) throw new InvalidDataException("Booking data is incomplete. Restore the last committed backup.");
        }
    }

    private Booking Decrypt(string line)
    {
        try
        {
            var packed = Convert.FromBase64String(line);
            if (packed.Length < 29) throw new InvalidDataException("Booking data is damaged.");
            var plaintext = new byte[packed.Length - 28];
            try
            {
                using var aes = new AesGcm(_key, 16);
                aes.Decrypt(packed.AsSpan(0, 12), packed.AsSpan(28), packed.AsSpan(12, 16), plaintext);
                return JsonSerializer.Deserialize<Booking>(plaintext)
                    ?? throw new InvalidDataException("Booking data is damaged.");
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        catch (FormatException ex) { throw new InvalidDataException("Booking data is damaged.", ex); }
        catch (JsonException ex) { throw new InvalidDataException("Booking data is damaged.", ex); }
    }
}

public sealed record BookingHistorySummary(int TotalCount, int AcceptedCount, int RoundTripCount,
    int DistanceCount, decimal TotalDistanceKm);
public sealed record BookingHistoryPage(IReadOnlyList<Booking> Items, bool HasMore,
    int MatchingCount, BookingHistorySummary Summary);
