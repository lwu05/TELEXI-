using System.Threading.RateLimiting;
using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using System.Security.Cryptography.X509Certificates;
using Telexi.Services;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Http.Features;
using System.Globalization;
using Microsoft.AspNetCore.Diagnostics;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("pricing.config.json", optional: false, reloadOnChange: true);
if (!builder.Environment.IsDevelopment()) ProductionConfiguration.Validate(builder.Configuration);
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 16 * 1024;
    options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
});

var trustedProxyAddresses = (builder.Configuration["Security:KnownProxies"] ?? string.Empty)
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(address => IPAddress.TryParse(address, out var parsed)
        ? parsed : throw new InvalidOperationException("Security:KnownProxies contains an invalid IP address."))
    .ToArray();
if (trustedProxyAddresses.Length > 0)
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        foreach (var address in trustedProxyAddresses) options.KnownProxies.Add(address);
    });

var dataDirectory = PrivateDataDirectory.Resolve(builder.Configuration, builder.Environment);
using var dataLease = new DataDirectoryLease(dataDirectory);
var keyDirectory = new DirectoryInfo(Path.Combine(dataDirectory, "antiforgery-keys"));
keyDirectory.Create();
var protection = builder.Services.AddDataProtection()
    .SetApplicationName("Telexi")
    .PersistKeysToFileSystem(keyDirectory);
if (OperatingSystem.IsWindows())
    protection.ProtectKeysWithDpapi();
else
{
    var certificatePath = builder.Configuration["Security:CertificatePath"];
    var certificatePassword = builder.Configuration["Security:CertificatePassword"];
    if (string.IsNullOrWhiteSpace(certificatePath) || string.IsNullOrWhiteSpace(certificatePassword))
        throw new InvalidOperationException("A key protection certificate is required on non-Windows hosts.");
    protection.ProtectKeysWithCertificate(X509CertificateLoader.LoadPkcs12FromFile(certificatePath, certificatePassword));
}

builder.Services.AddControllersWithViews().AddJsonOptions(options => options.JsonSerializerOptions.MaxDepth = 16);
builder.Services.Configure<FormOptions>(options =>
{
    options.ValueCountLimit = 32;
    options.ValueLengthLimit = 4096;
    options.MultipartBodyLengthLimit = 8192;
});
builder.Services.AddAntiforgery(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
        ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "TelexiAdmin";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.LoginPath = "/admin/login";
        options.AccessDeniedPath = "/admin/login";
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = false;
        options.Events.OnValidatePrincipal = async context =>
        {
            var password = context.HttpContext.RequestServices.GetRequiredService<AdminPassword>();
            if (password.SessionVersion is null ||
                context.Principal?.FindFirst(AdminPassword.SessionVersionClaim)?.Value != password.SessionVersion)
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });
builder.Services.AddSingleton<EncryptedBookingStore>();
builder.Services.AddSingleton<EncryptedBookingStatusStore>();
builder.Services.AddSingleton<EncryptedDriverStore>();
builder.Services.AddSingleton<AdminPassword>();
builder.Services.AddSingleton<TelegramNotifier>();
builder.Services.AddSingleton<TelegramPollingState>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<TelegramNotifier>());
builder.Services.AddHostedService<DispatchReminderService>();
builder.Services.AddHostedService<DriverDispatchService>();
builder.Services.AddHostedService<InitialBookingNotificationService>();
builder.Services.AddSingleton<VietmapClient>();
builder.Services.AddSingleton<RouteCache>();
builder.Services.AddSingleton<VerifiedMapPoint>();
builder.Services.AddSingleton<QuoteService>();
builder.Services.AddSingleton<BookingSubmissionGuard>();
builder.Services.Configure<PricingConfig>(builder.Configuration.GetSection("Pricing"));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Bound expensive work across IPs as well as limiting each caller.
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        var (group, limit) = action?.ControllerName switch
        {
            "Maps" => ("maps", 16),
            "Admin" when action.ActionName == "Login" && HttpMethods.IsPost(context.Request.Method) => ("login", 2),
            "Admin" => ("admin", 4),
            "Booking" when action.ActionName is "Create" or "SendMessage" or "Cancel" => ("write", 8),
            "Booking" => ("public", 128),
            _ => ("other", 128)
        };
        return RateLimitPartition.GetConcurrencyLimiter(group, _ => new ConcurrencyLimiterOptions
        {
            PermitLimit = limit, QueueLimit = 0
        });
    });
    options.OnRejected = async (context, cancellationToken) =>
    {
        var seconds = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
            ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)) : 3;
        context.HttpContext.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        await context.HttpContext.Response.WriteAsJsonAsync(new
        {
            success = false, message = "Hệ thống đang bận hoặc bạn thao tác quá nhanh. Vui lòng chờ rồi thử lại; gọi hotline nếu cần gấp."
        }, cancellationToken);
    };
    options.AddPolicy("submissions", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("maps", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 40,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("booking-status", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 180,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("admin-login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    options.AddPolicy("admin-tests", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 5,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

var app = builder.Build();

// Validate critical configuration before accepting requests.
_ = app.Services.GetRequiredService<EncryptedBookingStore>();
_ = app.Services.GetRequiredService<EncryptedBookingStatusStore>();
_ = app.Services.GetRequiredService<EncryptedDriverStore>();
await app.Services.GetRequiredService<EncryptedBookingStore>().RestoreSubmissionsAsync(
    app.Services.GetRequiredService<BookingSubmissionGuard>(), CancellationToken.None);
app.Services.GetRequiredService<EncryptedBookingStatusStore>().ReconcileInitialNotifications(
    app.Services.GetRequiredService<EncryptedBookingStore>());

if (trustedProxyAddresses.Length > 0) app.UseForwardedHeaders();
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    context.Response.StatusCode = error is BadHttpRequestException badRequest ? badRequest.StatusCode : 500;
    context.Response.Headers.CacheControl = "no-store";
    var message = context.Response.StatusCode == 413
        ? "Yêu cầu vượt dung lượng cho phép. Vui lòng rút gọn nội dung."
        : "Đã xảy ra lỗi hệ thống. Vui lòng thử lại hoặc gọi hotline.";
    await context.Response.WriteAsJsonAsync(new { success = false, message });
}));
if (!app.Environment.IsDevelopment()) app.UseHsts();
app.UseHttpsRedirection();
app.Use(async (context, next) =>
{
    context.Response.Headers.XContentTypeOptions = "nosniff";
    context.Response.Headers.XFrameOptions = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "geolocation=(self), camera=(), microphone=()";
    context.Response.Headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data: https://tile.openstreetmap.org; style-src 'self'; script-src 'self'; connect-src 'self'; form-action 'self'; base-uri 'self'; frame-ancestors 'none'";
    await next();
});
// Serve plain asset URLs directly; precompressed build endpoints are not present in every run layout.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context => context.Context.Response.Headers.CacheControl =
        context.Context.Request.Query.ContainsKey("v")
            ? "public,max-age=31536000,immutable" : "public,max-age=3600"
});
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapStaticAssets();
app.MapControllerRoute("default", "{controller=Booking}/{action=Index}/{id?}").WithStaticAssets();

app.Run();
