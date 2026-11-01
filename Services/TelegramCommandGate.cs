namespace Telexi.Services;

// Bound unsolicited /start traffic without allowing strangers to consume registered drivers' slots.
public sealed class TelegramCommandGate(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<string, DateTimeOffset> _known = [];
    private readonly Dictionary<string, DateTimeOffset> _unknown = [];
    private readonly object _sync = new();
    private DateTimeOffset _window;
    private int _unknownCount;

    public bool Allow(string chat, bool registered)
    {
        lock (_sync)
        {
            var now = _time.GetUtcNow();
            if (now >= _window)
            {
                _unknown.Clear();
                _known.Clear();
                _unknownCount = 0;
                _window = now.AddMinutes(1);
            }
            var entries = registered ? _known : _unknown;
            if (entries.TryGetValue(chat, out var next) && next > now) return false;
            if (!registered && _unknownCount >= 10 || registered && entries.Count >= 100 && !entries.ContainsKey(chat))
                return false;
            if (!registered) _unknownCount++;
            entries[chat] = now.AddSeconds(registered ? 1 : 30);
            return true;
        }
    }
}
