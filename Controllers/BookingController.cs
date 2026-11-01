using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Telexi.Models;
using Telexi.Services;

namespace Telexi.Controllers;

public sealed class BookingController : Controller
{
    private readonly EncryptedBookingStore _store;
    private readonly TelegramNotifier _notifier;
    private readonly QuoteService _quotes;
    private readonly BookingSubmissionGuard _submissions;
    private readonly EncryptedBookingStatusStore _statuses;
    private readonly VerifiedMapPoint _verifiedPoints;
    private readonly ILogger<BookingController> _logger;

    public BookingController(EncryptedBookingStore store, TelegramNotifier notifier, QuoteService quotes,
        BookingSubmissionGuard submissions, EncryptedBookingStatusStore statuses,
        VerifiedMapPoint verifiedPoints, ILogger<BookingController> logger)
    {
        _store = store;
        _notifier = notifier;
        _quotes = quotes;
        _submissions = submissions;
        _statuses = statuses;
        _verifiedPoints = verifiedPoints;
        _logger = logger;
    }

    [HttpGet]
    public IActionResult Index() => View();

    [HttpGet]
    public IActionResult Privacy() => View();

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("submissions")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> Create([FromBody] BookingRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        if (request is not null && !string.IsNullOrWhiteSpace(request.Website))
            return Ok(new { success = true, message = "Đã nhận yêu cầu." });
        if (request is null || !ModelState.IsValid || request.RequestId == Guid.Empty)
            return BadRequest(new { success = false, message = "Thông tin đặt xe chưa hợp lệ." });

        if (!_notifier.IsConfigured)
            return StatusCode(503, new { success = false, message = "Dịch vụ đặt xe đang tạm gián đoạn. Vui lòng gọi hotline." });

        var hasVerifiedRoute = _verifiedPoints.IsValid(request.PickupPoint, request.PickupLocation)
            && _verifiedPoints.IsValid(request.DropoffPoint, request.DropoffLocation);
        var pickupPoint = hasVerifiedRoute ? VerifiedMapPoint.WithoutProof(request.PickupPoint!) : null;
        var dropoffPoint = hasVerifiedRoute ? VerifiedMapPoint.WithoutProof(request.DropoffPoint!) : null;
        var now = DateTimeOffset.UtcNow;
        var phone = InputRules.Clean(request.PhoneNumber);
        if (!InputRules.ValidPhone(phone)
            || !InputRules.ValidSingleLine(request.CustomerName, 2, 100)
            || !InputRules.ValidSingleLine(request.PickupLocation, 3, 200)
            || !InputRules.ValidSingleLine(request.DropoffLocation, 3, 200)
            || InputRules.Clean(request.PickupLocation).Equals(InputRules.Clean(request.DropoffLocation), StringComparison.OrdinalIgnoreCase)
            || request.ServiceType is not ("4-seater" or "7-seater")
            || (request.PickupPoint is not null && !VietmapClient.IsVietnamPoint(request.PickupPoint))
            || (request.DropoffPoint is not null && !VietmapClient.IsVietnamPoint(request.DropoffPoint)))
            return BadRequest(new { success = false, message = "Số điện thoại, loại xe hoặc thời gian chuyến đi chưa hợp lệ." });

        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request)));
        var (accepted, existingCode, existingStatusToken) = _submissions.Start(request.RequestId, fingerprint);
        if (!accepted)
            return existingCode is null
                ? Conflict(new { success = false, message = "Yêu cầu đang được xử lý hoặc đã thay đổi. Vui lòng giữ nguyên thông tin để thử lại; gọi hotline nếu cần sửa chuyến." })
                : Ok(new { success = true, bookingCode = existingCode, statusToken = existingStatusToken,
                    message = "Yêu cầu này đã được ghi nhận trước đó." });

        var completed = false;
        Booking booking;
        string statusToken = string.Empty;
        try
        {
            // A committed retry has already returned above, even if its pickup time has since passed.
            var timeError = BookingTimeRules.Validate(request.PickupTime, request.ReturnTime, request.IsRoundTrip, now);
            if (timeError is not null) return BadRequest(new { success = false, message = timeError });

            QuoteResult quote;
            try
            {
                quote = await _quotes.EstimateAsync(new MapRouteRequest
                {
                    Pickup = pickupPoint,
                    Dropoff = dropoffPoint,
                    ServiceType = request.ServiceType,
                    PickupTime = request.PickupTime ?? now,
                    IsRoundTrip = request.IsRoundTrip,
                    IsAirport = request.IsAirport,
                    IsStation = request.IsStation,
                    PickupLocation = request.PickupLocation,
                    DropoffLocation = request.DropoffLocation
                }, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Route estimate failed; booking will proceed without an estimate");
                quote = new QuoteResult(null, null);
            }

            timeError = BookingTimeRules.Validate(request.PickupTime, request.ReturnTime, request.IsRoundTrip,
                now, quote.Route?.DurationMinutes);
            if (timeError is not null) return BadRequest(new { success = false, message = timeError });

            booking = new Booking(
                BookingCode.Create(now),
                InputRules.Clean(request.CustomerName), phone,
                InputRules.Clean(request.PickupLocation), InputRules.Clean(request.DropoffLocation),
                request.ServiceType, request.PickupTime, now,
                quote.Route?.DistanceKm, quote.Route?.DurationMinutes,
                quote.Price?.Low, quote.Price?.High,
                request.IsRoundTrip, request.IsAirport, request.IsStation,
                pickupPoint, dropoffPoint, request.ReturnTime,
                quote.ReturnRoute?.DistanceKm, quote.ReturnRoute?.DurationMinutes);

            try
            {
                statusToken = _statuses.Register(booking.Code, booking.ServiceType, booking.PickupTime,
                    queueInitialNotification: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                _logger.LogError(ex, "Could not create booking status {BookingCode}", booking.Code);
                return StatusCode(503, new { success = false, message = "Chưa thể ghi nhận đơn. Vui lòng gọi hotline." });
            }

            try
            {
                booking = booking with { Submission = new BookingSubmissionReceipt(request.RequestId,
                    fingerprint, statusToken, DateTimeOffset.UtcNow + BookingSubmissionGuard.Retention),
                    QueueInitialNotification = true };
                await _store.SaveAsync(booking, CancellationToken.None);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                _logger.LogError(ex, "Could not save booking {BookingCode}", booking.Code);
                try { _statuses.Cancel(booking.Code); }
                catch (Exception cleanupError) when (cleanupError is IOException or UnauthorizedAccessException or CryptographicException)
                {
                    _logger.LogError(cleanupError, "Could not remove failed booking status {BookingCode}", booking.Code);
                }
                return StatusCode(503, new { success = false, message = "Chưa thể ghi nhận đơn. Vui lòng gọi hotline." });
            }

            _submissions.Complete(request.RequestId, booking.Code, statusToken);
            completed = true;
        }
        finally
        {
            if (!completed) _submissions.Abort(request.RequestId);
        }

        // The worker sends committed requests independently of this HTTP connection.
        return Ok(new
        {
            success = true,
            bookingCode = booking.Code,
            statusToken,
            distanceKm = booking.DistanceKm,
            returnDistanceKm = booking.ReturnDistanceKm,
            totalDistanceKm = booking.TotalDistanceKm,
            driverNotificationSent = false,
            driverNotificationPending = true,
            message = "Đã lưu yêu cầu và đang chuyển tới tài xế. Bạn có thể gọi hotline nếu cần gấp."
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("booking-status")]
    [RequestSizeLimit(1024)]
    public async Task<IActionResult> Cancel([FromBody] BookingStatusRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        if (request is null || !ModelState.IsValid || !BookingCode.IsValid(request.Code)) return NotFound();
        CustomerCancellationResult result;
        try { result = _statuses.TryCancelByCustomer(request.Code, request.Token); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            _logger.LogWarning("Could not cancel booking {BookingCode}", request.Code);
            return StatusCode(503, new { success = false, message = "Chưa thể hủy yêu cầu. Vui lòng thử lại hoặc gọi hotline." });
        }
        if (result == CustomerCancellationResult.NotFound) return NotFound();
        if (result == CustomerCancellationResult.Assigned)
            return Conflict(new { success = false, message = "Đã có tài xế nhận. Vui lòng liên hệ tài xế hoặc hotline để hủy chuyến." });
        if (result == CustomerCancellationResult.Cancelled)
            await _notifier.NotifyCustomerCancellationAsync(request.Code, CancellationToken.None);
        return Ok(new { success = true, message = "Bạn đã hủy yêu cầu đặt xe. Telexi đã đóng cuốc này." });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("booking-status")]
    [RequestSizeLimit(1024)]
    public IActionResult Status([FromBody] BookingStatusRequest? request)
    {
        if (request is null || !ModelState.IsValid || !BookingCode.IsValid(request.Code)) return NotFound();
        var status = _statuses.GetStatus(request.Code, request.Token);
        if (status is null) return NotFound();
        Response.Headers.CacheControl = "no-store";
        var assignment = status.Assignment;
        return Ok(new
        {
            state = BookingWorkflowRules.State(status),
            canCancel = status.CancelledAt is null && assignment is null,
            etaAt = assignment?.ArrivingAt,
            assigned = assignment is not null,
            driverReportedCall = assignment?.ContactedAt is not null,
            reassigning = assignment is null && status.PreviousAssignments.Count > 0,
            needsHelp = assignment is null && status.WaitingSince <= DateTimeOffset.UtcNow.AddMinutes(-5),
            contactOverdue = assignment is not null && assignment.ContactedAt is null
                && assignment.PickedUpAt is null && assignment.CompletedAt is null
                && assignment.AcceptedAt <= DateTimeOffset.UtcNow.AddMinutes(-5),
            operatorAlertSent = status.EscalatedAt is not null,
            notificationPending = status.PreviousAssignments.Count == 0 && status.InitialNotification?.Pending > 0,
            notificationNeedsHelp = status.PreviousAssignments.Count == 0
                && status.InitialNotification is { NeedsReview: > 0, DriversSent: 0 },
            driver = assignment is null ? null : new
            {
                name = assignment.Name,
                vehicleType = assignment.VehicleType,
                seatCount = assignment.SeatCount,
                licensePlate = assignment.LicensePlate,
                phoneNumber = assignment.PhoneNumber is { } driverPhone && InputRules.ValidPhone(driverPhone)
                    ? driverPhone : null
            }
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    [EnableRateLimiting("submissions")]
    [RequestSizeLimit(8192)]
    public async Task<IActionResult> SendMessage([FromBody] ContactRequest? request, CancellationToken cancellationToken)
    {
        if (request is not null && !string.IsNullOrWhiteSpace(request.Website))
            return Ok(new { success = true, message = "Đã nhận lời nhắn." });
        if (request is null || !ModelState.IsValid
            || !InputRules.ValidPhone(InputRules.Clean(request.Phone))
            || (request.Message is not null && InputRules.Clean(request.Message).Length is > 0 and < 3))
            return BadRequest(new { success = false, message = "Thông tin liên hệ chưa hợp lệ." });

        var message = new ContactRequest
        {
            Phone = InputRules.Clean(request.Phone),
            Message = request.Message?.Trim()
        };
        if (!await _notifier.SendContactAsync(message, cancellationToken))
            return StatusCode(503, new { success = false, message = "Chưa gửi được lời nhắn. Vui lòng gọi hotline." });

        return Ok(new { success = true, message = "Đã gửi lời nhắn." });
    }
}
