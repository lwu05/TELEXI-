using System.Reflection;

namespace Telexi.Services;

public static class ProductionConfiguration
{
    public static void Validate(IConfiguration configuration)
    {
        // Reviewed against Microsoft's .NET 10 release metadata on 2026-10-29.
        var minimum = new Version(10, 0, 14);
        var aspNetVersion = typeof(WebApplication).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0];
        if (Environment.Version < minimum || !Version.TryParse(aspNetVersion, out var aspNet) || aspNet < minimum)
            throw new InvalidOperationException("Production requires .NET and ASP.NET Core 10.0.14 or a newer .NET 10 security patch.");
        if (!new AdminPassword(configuration).IsConfigured)
            throw new InvalidOperationException("Configure Admin:PasswordHash before running in Production.");
        var hosts = configuration["AllowedHosts"]?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (hosts is null || hosts.Length == 0 || hosts.Any(host => host.Contains('*')))
            throw new InvalidOperationException("Set AllowedHosts to explicit host names before running in Production.");
    }
}
