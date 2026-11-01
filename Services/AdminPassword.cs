using System.Security.Cryptography;

namespace Telexi.Services;

public sealed class AdminPassword
{
    public const string SessionVersionClaim = "TelexiAdminVersion";
    private const int Iterations = 210_000;
    private readonly byte[]? _salt;
    private readonly byte[]? _hash;
    private readonly string? _sessionVersion;

    public AdminPassword(IConfiguration configuration)
    {
        var parts = configuration["Admin:PasswordHash"]?.Split(':');
        if (parts?.Length != 2) return;
        try
        {
            _salt = Convert.FromBase64String(parts[0]);
            _hash = Convert.FromBase64String(parts[1]);
            if (_salt.Length != 16 || _hash.Length != 32) { _salt = null; _hash = null; }
            else _sessionVersion = Convert.ToHexString(SHA256.HashData(_salt.Concat(_hash).ToArray()));
        }
        catch (FormatException) { _salt = null; _hash = null; }
    }

    public bool IsConfigured => _salt is not null && _hash is not null;

    public string? SessionVersion => _sessionVersion;

    public bool Verify(string password)
    {
        if (!IsConfigured || password.Length is < 8 or > 256) return false;
        var candidate = Rfc2898DeriveBytes.Pbkdf2(password, _salt!, Iterations, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(candidate, _hash!);
    }
}
