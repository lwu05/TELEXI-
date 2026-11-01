using System.Security.Cryptography;
using System.Text;

namespace Telexi.Services;

// Persist after handling an update, before acknowledging it in the next getUpdates request.
public sealed class TelegramPollingState
{
    private sealed record Checkpoint(string BotHash, long Offset, DateTimeOffset SavedAt);
    private readonly string _path;
    private readonly string _botHash;
    private readonly byte[] _key;
    private readonly TimeProvider _time;
    private long _offset;
    private DateTimeOffset _savedAt;
    public long Offset => _savedAt > _time.GetUtcNow().AddDays(-6) ? _offset : 0;

    public TelegramPollingState(IConfiguration configuration, IWebHostEnvironment environment,
        TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
        _key = Convert.FromBase64String(configuration["Security:DataKey"]
            ?? throw new InvalidOperationException("Security:DataKey is required."));
        _botHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            configuration["SiteSettings:TelegramBotToken"] ?? "")));
        var directory = PrivateDataDirectory.Resolve(configuration, environment);
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "telegram-polling.enc");
        if (!File.Exists(_path)) return;
        var saved = EncryptedFile.Read<Checkpoint>(_path, _key);
        if (saved.Offset < 0) throw new InvalidDataException("Invalid Telegram checkpoint.");
        // Telegram may choose a random update ID after a week without updates.
        if (saved.BotHash == _botHash) { _offset = saved.Offset; _savedAt = saved.SavedAt; }
    }

    public void Advance(long offset)
    {
        if (offset <= Offset) return;
        EncryptedFile.Write(_path, new Checkpoint(_botHash, offset, _time.GetUtcNow()), _key);
        _offset = offset;
        _savedAt = _time.GetUtcNow();
    }
}
