using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Telexi.Models;
using Telexi.Services;

namespace Telexi.Controllers;

[Authorize]
[Route("admin")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminController : Controller
{
    private readonly AdminPassword _password;
    private readonly EncryptedDriverStore _drivers;
    private readonly EncryptedBookingStore _bookings;
    private readonly EncryptedBookingStatusStore _statuses;
    private readonly TelegramNotifier _telegram;
    private readonly ILogger<AdminController> _logger;

    public AdminController(AdminPassword password, EncryptedDriverStore drivers,
        EncryptedBookingStore bookings, EncryptedBookingStatusStore statuses,
        TelegramNotifier telegram, ILogger<AdminController> logger)
    {
        _password = password;
        _drivers = drivers;
        _bookings = bookings;
        _statuses = statuses;
        _telegram = telegram;
        _logger = logger;
    }

    [HttpGet("")]
    public IActionResult Index(string? notice)
    {
        var text = notice switch
        {
            "added" => "Đã thêm tài xế. Hãy bấm Gửi thử để kiểm tra Telegram.",
            "duplicate" => "Chat ID đã tồn tại hoặc đã đạt giới hạn 20 tài xế.",
            "invalid" => "Thông tin tài xế chưa hợp lệ. Kiểm tra số điện thoại, số chỗ và biển số.",
            "updated" => "Đã cập nhật thông tin tài xế.",
            "saved" => "Đã cập nhật trạng thái tài xế.",
            "sent" => "Telegram đã nhận tin nhắn thử.",
            "failed" => "Chưa gửi được tin thử. Hãy kiểm tra chat ID và bảo tài xế bấm Start với bot.",
            "error" => "Chưa lưu được thay đổi. Vui lòng thử lại.",
            _ => null
        };
        return View(new AdminDashboardModel(_drivers.GetAll(), text, BusyDriverIds: _statuses.GetBusyDriverIds()));
    }

    [HttpGet("bookings")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Bookings([FromQuery] int page = 1, [FromQuery] string? q = null,
        [FromQuery] string sort = "newest", [FromQuery] string state = "all", CancellationToken cancellationToken = default)
    {
        if (page is < 1 or > 100 || q?.Length > 100 || sort is not ("newest" or "oldest")
            || state is not ("all" or "attention" or "waiting" or "uncontacted" or "reassigning" or "ontrip" or "completed" or "cancelled"))
            return BadRequest();
        var search = q?.Trim() ?? string.Empty;
        Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        try
        {
            var allDispatches = _statuses.GetAllDispatchesForAdmin();
            var assignments = allDispatches.Where(item => item.Value.Assignment is not null)
                .ToDictionary(item => item.Key, item => item.Value.Assignment!, StringComparer.Ordinal);
            var acceptedCodes = assignments.Keys.ToHashSet(StringComparer.Ordinal);
            var driverPhones = _drivers.GetAll().ToDictionary(driver => driver.Id, driver => driver.PhoneNumber);
            var finder = search.Length > 0 ? new BookingHistorySearch(search) : null;
            var history = await _bookings.ReadHistoryAsync(page, 20,
                acceptedCodes, cancellationToken,
                finder is null && state == "all" ? null : booking =>
                {
                    assignments.TryGetValue(booking.Code, out var driver);
                    var dispatch = allDispatches.GetValueOrDefault(booking.Code);
                    return BookingWorkflowRules.MatchesFilter(dispatch, state, DateTimeOffset.UtcNow)
                        && (finder is null || finder.Matches(booking, driver,
                            driver is null ? null : driverPhones.GetValueOrDefault(driver.DriverId), dispatch));
                }, sort == "oldest");
            var rows = history.Items.Select(booking => new AdminBookingRow(booking,
                assignments.GetValueOrDefault(booking.Code),
                assignments.TryGetValue(booking.Code, out var driver)
                    ? driverPhones.GetValueOrDefault(driver.DriverId) : null,
                allDispatches.GetValueOrDefault(booking.Code))).ToArray();
            return View(new AdminBookingHistoryModel(rows, page, history.HasMore, history.Summary,
                history.MatchingCount, search, sort, Filter: state,
                DriverStatistics: _statuses.GetDriverStatistics(),
                AttentionCount: allDispatches.Values.Count(status => BookingWorkflowRules.NeedsAttention(status, DateTimeOffset.UtcNow)),
                CompletedCount: allDispatches.Values.Count(status => BookingWorkflowRules.State(status) == "completed"),
                CancelledCount: allDispatches.Values.Count(status => status.CancelledAt is not null),
                OnTripCount: allDispatches.Values.Count(status => BookingWorkflowRules.State(status) == "ontrip")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or CryptographicException or InvalidDataException)
        {
            _logger.LogWarning("Could not load encrypted booking history");
            return View(new AdminBookingHistoryModel([], page, false, new BookingHistorySummary(0, 0, 0, 0, 0),
                0, search, sort,
                "Chưa tải được lịch sử đơn hàng. Vui lòng thử lại sau.", Filter: state));
        }
    }

    [HttpPost("bookings/retry-notification")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("admin-tests")]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> RetryNotification([FromForm] string code,
        [FromForm] bool acknowledgeDuplicate, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || !acknowledgeDuplicate || !BookingCode.IsValid(code)) return BadRequest();
        var booking = await _bookings.FindByCodeAsync(code, cancellationToken);
        if (booking is not { QueueInitialNotification: true }) return NotFound();
        if (_statuses.RetryInitialNotification(code)) _bookings.ScheduleInitialNotification(code);
        return RedirectToAction(nameof(Bookings), new { q = code });
    }

    [AllowAnonymous]
    [HttpGet("login")]
    public IActionResult Login()
    {
        if (User.Identity?.IsAuthenticated == true) return RedirectToAction(nameof(Index));
        ViewData["Configured"] = _password.IsConfigured;
        return View();
    }

    [AllowAnonymous]
    [HttpPost("login")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("admin-login")]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Login([FromForm] AdminLoginRequest request)
    {
        if (!ModelState.IsValid || !_password.Verify(request.Password))
        {
            ViewData["Configured"] = _password.IsConfigured;
            ViewData["Error"] = "Đăng nhập chưa thành công.";
            return View();
        }
        var identity = new ClaimsIdentity([
            new Claim(ClaimTypes.Name, "Telexi operator"),
            new Claim(AdminPassword.SessionVersionClaim, _password.SessionVersion!)
        ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = false });
        return RedirectToAction(nameof(Index));
    }

    [HttpPost("add")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(2048)]
    public IActionResult Add([FromForm] DriverInput input)
    {
        if (!ModelState.IsValid || !ValidDetails(input)
            || !long.TryParse(input.ChatId, out var privateChatId) || privateChatId <= 0)
            return RedirectToAction(nameof(Index), new { notice = "invalid" });
        try
        {
            return RedirectToAction(nameof(Index), new
            {
                notice = _drivers.Add(InputRules.Clean(input.Name), input.ChatId,
                    InputRules.Clean(input.PhoneNumber), input.SeatCount,
                    InputRules.Clean(input.VehicleType), InputRules.Clean(input.LicensePlate).ToUpperInvariant())
                    ? "added" : "duplicate"
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _logger.LogError(ex, "Could not save driver list");
            return RedirectToAction(nameof(Index), new { notice = "error" });
        }
    }

    [HttpPost("update")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(2048)]
    public IActionResult Update([FromForm] Guid id, [FromForm] DriverDetailsInput input)
    {
        if (!ModelState.IsValid || !ValidDetails(input))
            return RedirectToAction(nameof(Index), new { notice = "invalid" });
        try
        {
            return RedirectToAction(nameof(Index), new
            {
                notice = _drivers.UpdateDetails(id, InputRules.Clean(input.Name),
                    InputRules.Clean(input.PhoneNumber), input.SeatCount,
                    InputRules.Clean(input.VehicleType), InputRules.Clean(input.LicensePlate).ToUpperInvariant())
                    ? "updated" : "error"
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _logger.LogError(ex, "Could not update driver details");
            return RedirectToAction(nameof(Index), new { notice = "error" });
        }
    }

    [HttpPost("toggle")]
    [ValidateAntiForgeryToken]
    [RequestSizeLimit(2048)]
    public IActionResult Toggle([FromForm] Guid id, [FromForm] bool active)
    {
        try
        {
            return RedirectToAction(nameof(Index), new
            {
                notice = _drivers.SetActive(id, active) ? "saved" : "error"
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _logger.LogError(ex, "Could not update driver list");
            return RedirectToAction(nameof(Index), new { notice = "error" });
        }
    }

    [HttpPost("test")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("admin-tests")]
    [RequestSizeLimit(2048)]
    public async Task<IActionResult> Test([FromForm] Guid id, CancellationToken cancellationToken)
    {
        var driver = _drivers.GetAll().FirstOrDefault(item => item.Id == id);
        if (driver is null) return NotFound();
        var sent = await _telegram.SendDriverTestAsync(driver.ChatId, cancellationToken);
        return RedirectToAction(nameof(Index), new { notice = sent ? "sent" : "failed" });
    }

    [HttpPost("chats")]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("admin-tests")]
    public async Task<IActionResult> Chats(CancellationToken cancellationToken)
    {
        var recent = await _telegram.GetRecentChatsAsync(cancellationToken);
        return View("Index", new AdminDashboardModel(_drivers.GetAll(),
            recent.Count == 0 ? "Chưa tìm thấy cuộc trò chuyện /start gần đây. Bạn vẫn có thể nhập chat ID bằng tay." : null,
            recent, _statuses.GetBusyDriverIds()));
    }

    [HttpPost("logout")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return RedirectToAction(nameof(Login));
    }

    private static bool ValidDetails(DriverDetailsInput input) =>
        InputRules.ValidSingleLine(input.Name, 2, 80)
        && InputRules.ValidPhone(input.PhoneNumber)
        && input.SeatCount is 4 or 7
        && InputRules.ValidSingleLine(input.VehicleType, 2, 50)
        && InputRules.ValidSingleLine(input.LicensePlate, 5, 20);
}
