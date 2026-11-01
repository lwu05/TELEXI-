namespace Telexi.Services;

public static class PrivateDataDirectory
{
    public static string Resolve(IConfiguration configuration, IWebHostEnvironment environment)
    {
        var configured = configuration["Security:DataDirectory"];
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(environment.ContentRootPath, "App_Data") : configured));
        var webRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(environment.WebRootPath
            ?? Path.Combine(environment.ContentRootPath, "wwwroot")));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (directory.Equals(webRoot, comparison)
            || directory.StartsWith(webRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException("Data directory must be outside wwwroot.");
        return directory;
    }
}

// A second process must not maintain a competing in-memory dispatch state.
public sealed class DataDirectoryLease : IDisposable
{
    private readonly FileStream _lease;

    public DataDirectoryLease(string directory)
    {
        Directory.CreateDirectory(directory);
        try
        {
            _lease = new FileStream(Path.Combine(directory, ".telexi.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Cannot lock Telexi data directory. Stop the other instance or check storage access.");
        }
    }

    public void Dispose() => _lease.Dispose();
}
