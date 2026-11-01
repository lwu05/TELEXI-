using System.Security.Cryptography;
using System.Text.Json;

namespace Telexi.Services;

public sealed record DriverRecipient(Guid Id, string Name, string ChatId, bool Active,
    string? PhoneNumber = null, int? SeatCount = null, string? VehicleType = null,
    string? LicensePlate = null, bool Available = true);

public sealed class EncryptedDriverStore
{
    private readonly byte[] _key;
    private readonly string _path;
    private readonly object _sync = new();
    private List<DriverRecipient> _drivers;

    public EncryptedDriverStore(IConfiguration configuration, IWebHostEnvironment environment)
    {
        _key = Convert.FromBase64String(configuration["Security:DataKey"]
            ?? throw new InvalidOperationException("Security:DataKey is required."));
        if (_key.Length != 32) throw new InvalidOperationException("Security:DataKey must contain 32 bytes.");
        var directory = PrivateDataDirectory.Resolve(configuration, environment);
        Directory.CreateDirectory(directory);
        _path = Path.Combine(directory, "drivers.json.enc");
        _drivers = File.Exists(_path) ? EncryptedFile.Read<List<DriverRecipient>>(_path, _key) : [];
    }

    public IReadOnlyList<DriverRecipient> GetAll()
    {
        lock (_sync) return _drivers.ToArray();
    }

    public IReadOnlyList<DriverRecipient> GetActive()
    {
        lock (_sync) return _drivers.Where(driver => driver.Active).ToArray();
    }

    public bool Add(string name, string chatId, string phoneNumber, int seatCount,
        string vehicleType, string licensePlate)
    {
        if (!long.TryParse(chatId, out var privateId) || privateId <= 0
            || privateId.ToString(System.Globalization.CultureInfo.InvariantCulture) != chatId
            || seatCount is not (4 or 7)) return false;
        lock (_sync)
        {
            if (_drivers.Count >= 20 || _drivers.Any(driver => driver.ChatId == chatId)) return false;
            var updated = new List<DriverRecipient>(_drivers)
            {
                new(Guid.NewGuid(), name, chatId, true, phoneNumber, seatCount,
                    vehicleType, licensePlate)
            };
            Save(updated);
            _drivers = updated;
            return true;
        }
    }

    public bool UpdateDetails(Guid id, string name, string phoneNumber, int seatCount,
        string vehicleType, string licensePlate)
    {
        lock (_sync)
        {
            var index = _drivers.FindIndex(driver => driver.Id == id);
            if (index < 0) return false;
            var updated = new List<DriverRecipient>(_drivers);
            updated[index] = updated[index] with
            {
                Name = name,
                PhoneNumber = phoneNumber,
                SeatCount = seatCount,
                VehicleType = vehicleType,
                LicensePlate = licensePlate
            };
            Save(updated);
            _drivers = updated;
            return true;
        }
    }

    public bool SetActive(Guid id, bool active)
    {
        lock (_sync)
        {
            var index = _drivers.FindIndex(driver => driver.Id == id);
            if (index < 0) return false;
            var updated = new List<DriverRecipient>(_drivers);
            updated[index] = updated[index] with { Active = active };
            Save(updated);
            _drivers = updated;
            return true;
        }
    }

    public bool SetAvailability(Guid id, bool available)
    {
        lock (_sync)
        {
            var index = _drivers.FindIndex(driver => driver.Id == id);
            if (index < 0) return false;
            if (_drivers[index].Available == available) return true;
            var updated = new List<DriverRecipient>(_drivers);
            updated[index] = updated[index] with { Available = available };
            Save(updated);
            _drivers = updated;
            return true;
        }
    }

    private void Save(List<DriverRecipient> drivers) => EncryptedFile.Write(_path, drivers, _key);
}
