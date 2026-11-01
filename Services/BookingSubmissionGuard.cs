using Telexi.Models;

namespace Telexi.Services;

public sealed class BookingSubmissionGuard
{
    private const int Capacity = 10_000;
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);
    private readonly object _sync = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<Guid, (string? Code, string? StatusToken, DateTimeOffset CreatedAt, string? Fingerprint)> _submissions = [];
    private DateTimeOffset _nextCleanup;

    public BookingSubmissionGuard(TimeProvider? timeProvider = null) => _time = timeProvider ?? TimeProvider.System;

    public (bool Accepted, string? ExistingCode, string? ExistingStatusToken) Start(Guid requestId, string? fingerprint = null)
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            if (now >= _nextCleanup)
            {
                var cutoff = now - Retention;
                foreach (var key in _submissions.Where(entry => entry.Value.CreatedAt < cutoff).Select(entry => entry.Key).ToArray())
                    _submissions.Remove(key);
                _nextCleanup = now.AddMinutes(1);
            }
            if (_submissions.TryGetValue(requestId, out var current))
                return current.Fingerprint == fingerprint ? (false, current.Code, current.StatusToken) : (false, null, null);
            if (_submissions.Count >= Capacity) return (false, null, null);
            _submissions.Add(requestId, (null, null, now, fingerprint));
            return (true, null, null);
        }
    }

    public void Complete(Guid requestId, string code, string statusToken)
    {
        lock (_sync)
        {
            if (_submissions.TryGetValue(requestId, out var existing))
                _submissions[requestId] = (code, statusToken, _time.GetUtcNow(), existing.Fingerprint);
        }
    }

    public void Abort(Guid requestId)
    {
        lock (_sync) _submissions.Remove(requestId);
    }

    public void Restore(string code, BookingSubmissionReceipt receipt)
    {
        lock (_sync)
        {
            if (receipt.ExpiresAt <= _time.GetUtcNow()) return;
            if (_submissions.ContainsKey(receipt.RequestId))
                throw new InvalidDataException("Duplicate booking submission receipt.");
            if (_submissions.Count >= Capacity)
                throw new InvalidOperationException("Too many unexpired submission receipts.");
            _submissions.Add(receipt.RequestId, (code, receipt.StatusToken,
                receipt.ExpiresAt - Retention, receipt.Fingerprint));
        }
    }
}
