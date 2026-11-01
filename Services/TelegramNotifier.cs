using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Telexi.Models;

namespace Telexi.Services;

public sealed record BookingDelivery(bool OperatorSent, int DriverCount, int DriversSent,
    bool MoreDriversPending = false)
{
    public bool AnySent => OperatorSent || DriversSent > 0;
}

public sealed partial class TelegramNotifier : BackgroundService
{
    public sealed record TelegramChatCandidate(string Display, string ChatId);

    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(12),
        MaxResponseContentBufferSize = 1_000_000
    };
    private readonly string? _token;
    private readonly HttpClient _client;
    private readonly string? _chatId;
    private readonly EncryptedDriverStore _drivers;
    private readonly EncryptedBookingStatusStore _statuses;
    private readonly EncryptedBookingStore _bookings;
    private readonly ILogger<TelegramNotifier> _logger;
    private readonly TelegramPollingState? _pollingState;
    private readonly TelegramCommandGate _commandGate = new();
    private readonly object _chatsLock = new();
    private readonly Dictionary<string, (TelegramChatCandidate Chat, DateTimeOffset Seen)> _recentChats = new();

    public TelegramNotifier(IConfiguration configuration, EncryptedDriverStore drivers,
        EncryptedBookingStatusStore statuses, EncryptedBookingStore bookings, ILogger<TelegramNotifier> logger,
        HttpClient? client = null, TelegramPollingState? pollingState = null)
    {
        _client = client ?? Client;
        _token = configuration["SiteSettings:TelegramBotToken"];
        _chatId = configuration["SiteSettings:TelegramChatId"];
        _drivers = drivers;
        _statuses = statuses;
        _bookings = bookings;
        _logger = logger;
        _pollingState = pollingState;
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(_token) && !string.IsNullOrWhiteSpace(_chatId);

    public async Task<BookingDelivery> SendBookingAsync(Booking booking, CancellationToken cancellationToken,
        bool redispatch = false)
    {
        var previousIds = _statuses.GetDispatchesForAdmin([booking.Code]).GetValueOrDefault(booking.Code)?
            .PreviousAssignments.Select(item => item.DriverId).ToHashSet() ?? [];
        previousIds.UnionWith(_statuses.GetBusyDriverIds());
        var plan = DriverDispatchRules.Plan(booking.ServiceType, _drivers.GetActive(), previousIds);
        try
        {
            if (!_statuses.PrepareDispatch(booking.Code, plan.PrioritizeFourSeats))
                return new BookingDelivery(false, 0, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException)
        {
            _logger.LogWarning("Could not prepare driver dispatch for booking {BookingCode}", booking.Code);
            var sent = await SendAsync(_chatId, FormatBooking(booking)
                + "\n⚠️ Chưa khởi tạo được phân cuốc. Vui lòng gọi khách để điều phối thủ công.", cancellationToken);
            return new BookingDelivery(sent, 0, 0);
        }

        var message = FormatBooking(booking);
        var operatorIndex = plan.Immediate.ToList().FindIndex(driver => driver.ChatId == _chatId);
        // Keep one booking message when the operator is also a registered driver.
        var operatorSend = operatorIndex < 0 && !redispatch
            ? SendBookableAsync(_chatId, message, booking.Code, cancellationToken, canAccept: false) : null;
        var results = await SendDriversAsync(booking.Code, message, plan.Immediate, cancellationToken,
            allowReferral: booking.ServiceType == "7-seater");
        var operatorResult = operatorSend is null ? (Sent: false, MessageId: (int?)null, Retryable: false) : await operatorSend;
        var operatorSent = operatorIndex >= 0 ? results[operatorIndex].Sent : operatorResult.Sent;
        if (!operatorSent && !redispatch)
            _logger.LogWarning("Telegram delivery failed for operator and booking {BookingCode}", booking.Code);
        var messages = results.Select(result => result.Message).OfType<TelegramBookingMessage>().ToList();
        if (operatorResult.MessageId is { } operatorMessageId)
            messages.Add(new TelegramBookingMessage(_chatId!, operatorMessageId, HasAcceptButton: false));
        await RememberMessagesAsync(booking.Code, messages.ToArray(), cancellationToken);

        // Failed primary delivery should not make the customer wait through the priority window.
        if (plan.PrioritizeFourSeats && results.All(result => !result.Sent))
        {
            try { _statuses.OpenSevenSeatsNow(booking.Code); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException)
            {
                _logger.LogWarning("Could not shorten dispatch priority for booking {BookingCode}", booking.Code);
            }
        }
        return new BookingDelivery(operatorSent, plan.Immediate.Count, results.Count(result => result.Sent),
            plan.PrioritizeFourSeats && plan.Deferred.Count > 0);
    }

    private static string FormatBooking(Booking booking)
    {
        var time = booking.PickupTime?.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm dd/MM/yyyy") ?? "Đi ngay";
        var distance = booking.DistanceKm is { } outward
            ? booking.IsRoundTrip
                ? booking.ReturnDistanceKm is { } back
                    ? $"{outward:0.##} km đi + {back:0.##} km về = {booking.TotalDistanceKm:0.##} km"
                    : $"{outward:0.##} km lượt đi; chưa tính được chiều về"
                : $"{outward:0.##} km · khoảng {booking.DurationMinutes} phút"
            : "Chưa có tuyến đường";
        var estimate = booking.EstimatedLow.HasValue && booking.EstimatedHigh.HasValue
            ? $"{booking.EstimatedLow:N0}–{booking.EstimatedHigh:N0}đ (tham khảo)" : "Liên hệ báo giá";
        var mapLink = booking.PickupPoint is not null && booking.DropoffPoint is not null
            ? $"https://www.openstreetmap.org/directions?engine=fossgis_osrm_car&route={booking.PickupPoint.Lat.ToString(CultureInfo.InvariantCulture)},{booking.PickupPoint.Lng.ToString(CultureInfo.InvariantCulture)}%3B{booking.DropoffPoint.Lat.ToString(CultureInfo.InvariantCulture)},{booking.DropoffPoint.Lng.ToString(CultureInfo.InvariantCulture)}"
            : "Chưa có tọa độ";
        var tripType = booking.IsRoundTrip ? "KHỨ HỒI" : "Một chiều";
        var returnDetails = booking.IsRoundTrip
            ? $"\nLượt về: {booking.DropoffLocation} → {booking.PickupLocation}\nGiờ về dự kiến: {(booking.ReturnTime?.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm dd/MM/yyyy") ?? "Chưa chọn; cần gọi khách xác nhận")}" : "";
        var finalNote = booking.IsRoundTrip
            ? "Giờ về, giá cuối cùng và phí cầu đường nếu có cần thống nhất qua điện thoại"
            : "Giá cuối cùng và phí cầu đường nếu có cần thống nhất qua điện thoại";
        return $"ĐƠN ĐẶT XE {booking.Code}\nLoại chuyến: {tripType}\nKhách: {booking.CustomerName}\nSĐT: {booking.PhoneNumber}\nĐón lượt đi: {booking.PickupLocation}\nĐến lượt đi: {booking.DropoffLocation}{returnDetails}\nXe khách đặt: {(booking.ServiceType == "7-seater" ? "7 chỗ" : "4 chỗ")}\nThời gian đón: {time}\nQuãng đường dự kiến: {distance}\nGiá tham khảo {(booking.IsRoundTrip ? "khứ hồi" : "lượt đi")}: {estimate}\nBản đồ lượt đi: {mapLink}\n{finalNote}";
    }

    private async Task<(bool Sent, TelegramBookingMessage? Message, bool Retryable)[]> SendDriversAsync(string code,
        string message, IReadOnlyList<DriverRecipient> drivers, CancellationToken cancellationToken,
        bool reuseMessages = false, bool allowReferral = false)
    {
        var existingMessages = reuseMessages ? _statuses.GetDriverMessages(code) : [];
        return await Task.WhenAll(drivers.Select(async driver =>
        {
            var existing = existingMessages.LastOrDefault(item => item.ChatId == driver.ChatId
                && !item.HasAcceptButton && !existingMessages.Any(other => other.ChatId == item.ChatId
                    && other.MessageId == item.MessageId && other.HasAcceptButton));
            var result = existing is not null
                ? (Sent: await PostAsync("editMessageReplyMarkup", new
                {
                    chat_id = existing.ChatId, message_id = existing.MessageId,
                    reply_markup = AcceptKeyboard(code, allowReferral)
                }, cancellationToken), MessageId: (int?)existing.MessageId, Retryable: true)
                : await SendBookableAsync(driver.ChatId,
                    message + "\nChỉ đến điểm đón sau khi bot xác nhận bạn đã nhận cuốc.", code, cancellationToken,
                    allowReferral: allowReferral);
            if (!result.Sent)
                _logger.LogWarning("Telegram delivery failed for driver {DriverId} and booking {BookingCode}",
                    driver.Id, code);
            return (result.Sent, Message: result.Sent && result.MessageId is { } messageId
                ? new TelegramBookingMessage(driver.ChatId, messageId) : null, result.Retryable);
        }));
    }

    public async Task SendSevenSeatFallbackAsync(PendingSevenSeatDispatch pending,
        CancellationToken cancellationToken)
    {
        var booking = await _bookings.FindByCodeAsync(pending.Code, cancellationToken);
        if (booking is null || !_statuses.GetDueSevenSeatDispatches()
            .Any(item => item.Code == pending.Code && item.OpensAt == pending.OpensAt)) return;
        var busy = _statuses.GetBusyDriverIds();
        var candidates = _drivers.GetActive().Where(driver => driver.SeatCount == 7 && !busy.Contains(driver.Id)
            && DriverDispatchRules.CanServe(booking.ServiceType, driver)
            && !pending.ExcludedDriverIds.Contains(driver.Id)
            && !pending.NotifiedDriverIds.Contains(driver.Id)).ToArray();
        var initialStates = _statuses.GetInitialRecipientStates(pending.Code);
        var initialStillSending = candidates.Any(driver => initialStates.TryGetValue(driver.ChatId, out var state)
            && state is NotificationDeliveryState.Pending or NotificationDeliveryState.Sending);
        // A shared operator/driver chat may already have an in-flight or uncertain initial message.
        candidates = candidates.Where(driver => !initialStates.TryGetValue(driver.ChatId, out var state)
            || state is NotificationDeliveryState.Sent or NotificationDeliveryState.Skipped).ToArray();
        if (candidates.Length == 0)
        {
            _statuses.RecordSevenSeatDelivery(pending, [], completed: !initialStillSending);
            return;
        }
        var reserved = _statuses.BeginSevenSeatDelivery(pending, candidates.Select(driver => driver.Id));
        var drivers = candidates.Where(driver => reserved.Contains(driver.Id)).ToArray();
        if (drivers.Length == 0) return;
        var results = await SendDriversAsync(booking.Code, FormatBooking(booking)
            + "\nKhách đặt xe 4 chỗ; xe 7 chỗ có thể nhận thay. Cần xác nhận xe và giá với khách trước chuyến.", drivers,
            cancellationToken, reuseMessages: true);
        await RememberMessagesAsync(booking.Code,
            results.Select(result => result.Message).OfType<TelegramBookingMessage>().ToArray(), cancellationToken);
        _statuses.RecordSevenSeatDelivery(pending,
            drivers.Where((_, index) => results[index].Sent).Select(driver => driver.Id),
            completed: !initialStillSending && results.All(result => result.Sent || !result.Retryable),
            retryableDriverIds: drivers.Where((_, index) => !results[index].Sent && results[index].Retryable)
                .Select(driver => driver.Id));
    }

    private async Task RememberMessagesAsync(string code, TelegramBookingMessage[] messages,
        CancellationToken cancellationToken)
    {
        if (messages.Length > 0)
        {
            try
            {
                if (_statuses.SetDriverMessages(code, messages))
                    await RemoveBookingButtonsAsync(code, messages, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or System.Security.Cryptography.CryptographicException)
            {
                _logger.LogWarning("Could not save Telegram message references for booking {BookingCode}", code);
            }
        }
    }

    public Task<bool> SendContactAsync(ContactRequest contact, CancellationToken cancellationToken) =>
        SendAsync(_chatId, $"LỜI NHẮN MỚI\nSĐT: {contact.Phone}\nNội dung: {contact.Message ?? "Khách muốn được gọi lại"}", cancellationToken);

    public Task<bool> SendDriverTestAsync(string chatId, CancellationToken cancellationToken) =>
        SendAsync(chatId, "Telexi: kết nối thành công. Khi được bật nhận đơn, bạn sẽ thấy yêu cầu đặt xe mới ở đây.", cancellationToken);

    public Task<bool> SendDispatchAlertAsync(DispatchAlert alert, Booking? booking,
        CancellationToken cancellationToken)
    {
        var reason = alert.Kind == DispatchAlertKind.NoContact
            ? $"Tài xế {alert.DriverName} chưa báo đã gọi khách sau 5 phút nhận cuốc."
            : "Chưa có tài xế nhận cuốc sau 5 phút chờ.";
        var phone = booking is null ? "" : $"\nGọi khách: {booking.PhoneNumber}";
        return SendAsync(_chatId, $"⚠️ CẦN ĐIỀU PHỐI {alert.Code}\n{reason}{phone}\nVui lòng kiểm tra và sắp xếp xe; đây chưa phải cuộc gọi tự động.", cancellationToken);
    }

    public Task<IReadOnlyList<TelegramChatCandidate>> GetRecentChatsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_chatsLock)
            return Task.FromResult<IReadOnlyList<TelegramChatCandidate>>(_recentChats.Values
                .OrderByDescending(item => item.Seen).Take(20).Select(item => item.Chat).ToArray());
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrWhiteSpace(_token)) return;
        long offset = _pollingState?.Offset ?? 0;
        var warnedStatus = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                offset = _pollingState?.Offset ?? offset;
                using var response = await _client.PostAsJsonAsync(Api("getUpdates"), new
                {
                    offset, limit = 100, timeout = 5,
                    allowed_updates = new[] { "message", "callback_query" }
                }, stoppingToken);
                if (!response.IsSuccessStatusCode)
                {
                    var statusCode = (int)response.StatusCode;
                    if (warnedStatus != statusCode)
                    {
                        if (statusCode == 409)
                            _logger.LogWarning("Telegram updates unavailable: remove the existing bot webhook or stop the other polling process");
                        else
                            _logger.LogWarning("Telegram updates unavailable (HTTP {StatusCode})", statusCode);
                        warnedStatus = statusCode;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    continue;
                }
                warnedStatus = 0;
                await using var stream = await response.Content.ReadAsStreamAsync(stoppingToken);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: stoppingToken);
                if (json.RootElement.ValueKind != JsonValueKind.Object
                    || !json.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True
                    || !json.RootElement.TryGetProperty("result", out var updates)
                    || updates.ValueKind != JsonValueKind.Array) throw new JsonException("Invalid Telegram updates.");
                foreach (var update in updates.EnumerateArray())
                {
                    if (update.ValueKind != JsonValueKind.Object || !update.TryGetProperty("update_id", out var updateId)
                        || updateId.ValueKind != JsonValueKind.Number || !updateId.TryGetInt64(out var number)
                        || number < offset || number == long.MaxValue) continue;
                    await ProcessUpdateAsync(update, stoppingToken);
                    _pollingState?.Advance(number + 1);
                    offset = number + 1;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException
                or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                _logger.LogWarning("Telegram updates temporarily unavailable");
                try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    private async Task ProcessUpdateAsync(JsonElement update, CancellationToken cancellationToken)
    {
        if (update.ValueKind != JsonValueKind.Object) return;
        if (update.TryGetProperty("callback_query", out var callback)
            && callback.ValueKind == JsonValueKind.Object)
        {
            await ProcessCallbackAsync(callback, cancellationToken);
            return;
        }
        if (!update.TryGetProperty("message", out var message)
            || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String
            || text.GetString()!.Split(' ', 2)[0].Split('@', 2)[0] is not ("/start" or "/menu" or "/cuoc")
            || !message.TryGetProperty("chat", out var chat) || chat.ValueKind != JsonValueKind.Object
            || !IsPrivateChat(chat, out var chatId)) return;

        var driver = _drivers.GetAll().FirstOrDefault(item => item.ChatId == chatId);
        if (!_commandGate.Allow(chatId, driver is not null)) return;
        var name = chat.TryGetProperty("first_name", out var first) && first.ValueKind == JsonValueKind.String
            ? first.GetString() ?? "Tài xế" : "Tài xế";
        if (name.Length > 80) name = name[..80];
        lock (_chatsLock)
        {
            _recentChats[chatId] = (new TelegramChatCandidate(name, chatId), DateTimeOffset.UtcNow);
            if (_recentChats.Count > 100)
                foreach (var old in _recentChats.OrderBy(item => item.Value.Seen)
                    .Take(_recentChats.Count - 100).Select(item => item.Key).ToArray()) _recentChats.Remove(old);
        }
        if (driver is null)
            await SendAsync(chatId, "Bạn chưa được đăng ký làm tài xế. Hãy liên hệ chủ xe để xác minh và thêm hồ sơ trước khi nhận cuốc.", cancellationToken);
        else await SendAsync(chatId, DriverMenuText(driver), cancellationToken, DriverMenuKeyboard());
    }

    private async Task ProcessCallbackAsync(JsonElement callback, CancellationToken cancellationToken)
    {
        if (!callback.TryGetProperty("id", out var callbackIdValue)
            || callbackIdValue.ValueKind != JsonValueKind.String) return;
        var callbackId = callbackIdValue.GetString();
        if (!callback.TryGetProperty("message", out var sourceMessage) || sourceMessage.ValueKind != JsonValueKind.Object
            || !sourceMessage.TryGetProperty("chat", out var sourceChat) || !IsPrivateChat(sourceChat, out var sourceChatId)
            || !callback.TryGetProperty("from", out var sourceUser) || sourceUser.ValueKind != JsonValueKind.Object
            || !sourceUser.TryGetProperty("id", out var sourceUserId) || sourceUserId.ValueKind != JsonValueKind.Number
            || !sourceUserId.TryGetInt64(out var sourceNumber)
            || sourceNumber.ToString(CultureInfo.InvariantCulture) != sourceChatId) return;
        if (!_drivers.GetAll().Any(driver => driver.ChatId == sourceChatId)
            && !_commandGate.Allow(sourceChatId, registered: false)) return;
        if (callback.TryGetProperty("data", out var menuData) && menuData.ValueKind == JsonValueKind.String
            && menuData.GetString() is { } menuAction && IsMenuAction(menuAction))
        {
            await ProcessMenuCallbackAsync(callback, callbackId!, menuAction, cancellationToken);
            return;
        }
        if (callback.TryGetProperty("data", out var driverActionData)
            && driverActionData.ValueKind == JsonValueKind.String
            && driverActionData.GetString() is { } driverAction
            && (driverAction.StartsWith("called:", StringComparison.Ordinal)
                || driverAction.StartsWith("release:", StringComparison.Ordinal)
                || driverAction.StartsWith("eta5:", StringComparison.Ordinal)
                || driverAction.StartsWith("eta10:", StringComparison.Ordinal)
                || driverAction.StartsWith("eta15:", StringComparison.Ordinal)
                || driverAction.StartsWith("pickup:", StringComparison.Ordinal)
                || driverAction.StartsWith("finish:", StringComparison.Ordinal)))
        {
            await ProcessDriverActionAsync(callback, callbackId!, driverAction, cancellationToken);
            return;
        }
        var reply = "Không thể nhận cuốc này.";
        string? acceptedCode = null;
        string? acceptedChat = null;
        string? acceptedName = null;
        string? acceptedPhone = null;
        TelegramBookingMessage? clickedMessage = null;
        var alreadyTaken = false;

        if (callback.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String
            && data.GetString() is { } action && TryParseAcceptance(action, out var parsedCode, out var referralId)
            && callback.TryGetProperty("from", out var from) && from.ValueKind == JsonValueKind.Object
            && from.TryGetProperty("id", out var fromIdValue) && fromIdValue.ValueKind == JsonValueKind.Number
            && fromIdValue.TryGetInt64(out var fromId)
            && callback.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object
            && message.TryGetProperty("chat", out var chat) && chat.ValueKind == JsonValueKind.Object
            && IsPrivateChat(chat, out var chatId)
            && chatId == fromId.ToString(CultureInfo.InvariantCulture))
        {
            var driver = _drivers.GetActive().FirstOrDefault(item => item.ChatId == chatId);
            if (driver is not null)
            {
                var code = parsedCode;
                Booking? booking = null;
                try { booking = await _bookings.FindByCodeAsync(code, cancellationToken); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or System.Security.Cryptography.CryptographicException or InvalidDataException)
                {
                    _logger.LogWarning("Could not read booking for driver acceptance {BookingCode}", code);
                }
                var result = booking is null ? BookingClaimResult.NotFound : _statuses.TryAccept(code, driver, referralId);
                reply = result switch
                {
                    BookingClaimResult.Accepted => "Đã nhận cuốc. Hãy gọi khách để xác nhận điểm đón và giá.",
                    BookingClaimResult.AlreadyYours => "Bạn đã nhận cuốc này. Hãy liên hệ khách.",
                    BookingClaimResult.AlreadyTaken => "Cuốc này đã có tài xế khác nhận. Vui lòng không đến điểm đón.",
                    BookingClaimResult.NotEligible => "Xe hoặc hồ sơ của bạn chưa phù hợp với cuốc này.",
                    BookingClaimResult.FourSeatPriority => "Cuốc này đang ưu tiên xe 4 chỗ trong 30 giây đầu. Vui lòng chờ bot thông báo.",
                    BookingClaimResult.Cancelled => "Khách đã hủy yêu cầu. Vui lòng không đến điểm đón.",
                    BookingClaimResult.DriverBusy => "Bạn đang bận hoặc có cuốc cần phục vụ. Hãy hoàn tất hoặc trả cuốc trước.",
                    BookingClaimResult.Completed => "Cuốc này đã được báo hoàn tất.",
                    _ => "Không tìm thấy cuốc này."
                };
                if (result == BookingClaimResult.Accepted)
                {
                    acceptedCode = code;
                    acceptedChat = chatId;
                    acceptedName = driver.Name;
                    acceptedPhone = booking!.PhoneNumber;
                }
                if ((result is BookingClaimResult.Accepted or BookingClaimResult.AlreadyYours
                    or BookingClaimResult.AlreadyTaken or BookingClaimResult.Cancelled or BookingClaimResult.Completed)
                    && message.TryGetProperty("message_id", out var messageIdValue)
                    && messageIdValue.ValueKind == JsonValueKind.Number && messageIdValue.TryGetInt32(out var messageId))
                    clickedMessage = new TelegramBookingMessage(chatId, messageId);
                alreadyTaken = result == BookingClaimResult.AlreadyTaken;
            }
        }

        await PostAsync("answerCallbackQuery", new
        {
            callback_query_id = callbackId, text = reply, show_alert = alreadyTaken
        }, cancellationToken);
        if (acceptedCode is null)
        {
            if (clickedMessage is not null) await RemoveBookingButtonAsync(clickedMessage, cancellationToken);
            return;
        }

        var messagesToClose = _statuses.GetDriverMessages(acceptedCode).ToList();
        if (clickedMessage is not null && !messagesToClose.Contains(clickedMessage))
            messagesToClose.Add(clickedMessage);

        var driverConfirmation = $"Bạn đã nhận cuốc {acceptedCode}.\nHãy gọi {acceptedPhone} để xác nhận chuyến và giá với khách hàng.";
        var phoneOffset = driverConfirmation.IndexOf(acceptedPhone!, StringComparison.Ordinal);
        if (!await PostAsync("sendMessage", new
            {
                chat_id = acceptedChat,
                text = driverConfirmation,
                entities = new[] { new { type = "phone_number", offset = phoneOffset, length = acceptedPhone!.Length } },
                reply_markup = TripKeyboard(acceptedCode,
                    _statuses.GetDispatchesForAdmin([acceptedCode])[acceptedCode].Assignment!)
            }, cancellationToken))
            _logger.LogWarning("Driver acceptance confirmation failed for booking {BookingCode}", acceptedCode);

        await RemoveBookingButtonsAsync(acceptedCode, messagesToClose, cancellationToken);

        if (_chatId != acceptedChat
            && !await SendAsync(_chatId, $"Cuốc {acceptedCode} đã được tài xế {acceptedName} nhận. Tài xế sẽ liên hệ khách để xác nhận.", cancellationToken))
            _logger.LogWarning("Operator acceptance confirmation failed for booking {BookingCode}", acceptedCode);
        var acceptedAssignment = _statuses.GetDispatchesForAdmin([acceptedCode])[acceptedCode].Assignment;
        if (acceptedAssignment?.ReferredByDriverId is { } sourceId)
        {
            var source = _drivers.GetAll().FirstOrDefault(item => item.Id == sourceId);
            if (source is not null) await SendAsync(source.ChatId,
                $"Tài xế {acceptedName} đã tự nhận cuốc {acceptedCode} bạn giới thiệu.", cancellationToken);
            if (_chatId != acceptedChat) await SendAsync(_chatId,
                $"Cuốc {acceptedCode}: người giới thiệu {acceptedAssignment.ReferredByName}; người nhận {acceptedName}.", cancellationToken);
        }
    }

    private async Task ProcessDriverActionAsync(JsonElement callback, string callbackId, string action,
        CancellationToken cancellationToken)
    {
        var parts = action.Split(':', 2);
        var code = parts.Length == 2 ? parts[1] : "";
        var isRelease = parts[0] == "release";
        var driver = CallbackDriver(callback, out var clickedMessage);
        var result = DispatchActionResult.NotFound;
        Booking? booking = null;
        if (BookingCode.IsValid(code) && driver is not null)
        {
            if (isRelease)
            {
                booking = await _bookings.FindByCodeAsync(code, cancellationToken);
                if (booking is not null) result = _statuses.TryRelease(code, driver.Id, out _);
            }
            else if (parts[0] == "called") result = _statuses.TryMarkContacted(code, driver.Id);
            else
            {
                var tripAction = parts[0] switch
                {
                    "eta5" => DriverTripAction.Eta5, "eta10" => DriverTripAction.Eta10,
                    "eta15" => DriverTripAction.Eta15, "pickup" => DriverTripAction.PickedUp,
                    _ => DriverTripAction.Completed
                };
                result = _statuses.TryProgress(code, driver.Id, tripAction);
            }
        }
        var reply = result switch
        {
            DispatchActionResult.Updated when isRelease => "Đã giao lại cuốc. Vui lòng không đến điểm đón.",
            DispatchActionResult.Updated => "Đã cập nhật trạng thái chuyến.",
            DispatchActionResult.AlreadyDone => "Trạng thái này đã được ghi nhận.",
            DispatchActionResult.NotYours => "Cuốc này hiện không thuộc về bạn.",
            DispatchActionResult.DriverBusy => "Bạn đang có cuốc khác cần phục vụ.",
            DispatchActionResult.InvalidState => "Bước này không còn phù hợp. Hãy mở Cuốc đang nhận để kiểm tra.",
            _ => "Không tìm thấy cuốc này."
        };
        await PostAsync("answerCallbackQuery", new
        {
            callback_query_id = callbackId, text = reply, show_alert = isRelease
        }, cancellationToken);
        if (result == DispatchActionResult.AlreadyDone && driver is not null && !isRelease)
        {
            await ShowDriverTripAsync(driver, code, clickedMessage, cancellationToken);
            return;
        }
        if (result != DispatchActionResult.Updated) return;

        if (!isRelease)
        {
            await ShowDriverTripAsync(driver!, code, clickedMessage, cancellationToken);
            if (parts[0] is "pickup" or "finish")
                await SendAsync(_chatId, $"Cuốc {code}: tài xế {driver!.Name} báo {(parts[0] == "pickup" ? "đã đón khách" : "hoàn tất cả chuyến") }.", cancellationToken);
            return;
        }
        if (clickedMessage is not null) await RemoveBookingButtonAsync(clickedMessage, cancellationToken);

        if (!await SendAsync(_chatId, $"⚠️ Tài xế {driver!.Name} không thể đón cuốc {code}. Đang giao lại cho tài xế khác. Gọi khách {booking!.PhoneNumber} nếu cần điều phối.", cancellationToken))
            _logger.LogWarning("Operator release notification failed for booking {BookingCode}", code);
        var delivery = await SendBookingAsync(booking!, cancellationToken, redispatch: true);
        if (delivery.DriversSent == 0)
            _logger.LogWarning("No replacement driver reached for booking {BookingCode}", code);
    }

    private static bool IsPrivateChat(JsonElement chat, out string chatId)
    {
        chatId = string.Empty;
        if (chat.ValueKind != JsonValueKind.Object || !chat.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String || type.GetString() != "private"
            || !chat.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number
            || !id.TryGetInt64(out var number) || number <= 0)
            return false;
        chatId = number.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private async Task<bool> SendAsync(string? chatId, string message, CancellationToken cancellationToken,
        object? replyMarkup = null)
    {
        if (string.IsNullOrWhiteSpace(_token) || string.IsNullOrWhiteSpace(chatId)) return false;
        object payload = replyMarkup is null
            ? new { chat_id = chatId, text = message }
            : new { chat_id = chatId, text = message, reply_markup = replyMarkup };
        return await PostAsync("sendMessage", payload, cancellationToken);
    }

    private static object AcceptKeyboard(string code, bool allowReferral = false, string? acceptance = null) => Keyboard(
        allowReferral
            ? [[new BotButton("✅ Nhận cuốc", acceptance ?? "accept:" + code)],
                [new BotButton("Giới thiệu tài xế 7 chỗ", "refs:" + code)]]
            : [[new BotButton("✅ Nhận cuốc", acceptance ?? "accept:" + code)]]);

    private async Task<(bool Sent, int? MessageId, bool Retryable)> SendBookableAsync(string? chatId, string message,
        string code, CancellationToken cancellationToken, bool canAccept = true, bool allowReferral = false,
        string? acceptance = null)
    {
        if (string.IsNullOrWhiteSpace(chatId)) return (false, null, false);
        var delivery = await SendApiResultAsync("sendMessage", new
        {
            chat_id = chatId, text = message,
            reply_markup = canAccept ? AcceptKeyboard(code, allowReferral, acceptance) : null
        }, cancellationToken);
        using var json = delivery.Document;
        if (json is null) return (false, null, delivery.Retryable);
        if (json.RootElement.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("message_id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt32(out var messageId))
            return (true, messageId, false);
        return (true, null, false);
    }

    private async Task RemoveBookingButtonsAsync(string code, IEnumerable<TelegramBookingMessage> messages,
        CancellationToken cancellationToken)
    {
        var results = await Task.WhenAll(messages.Where(message => message.HasAcceptButton)
            .DistinctBy(message => (message.ChatId, message.MessageId))
            .Select(message => RemoveBookingButtonAsync(message, cancellationToken)));
        if (results.Any(removed => !removed))
            _logger.LogWarning("Could not remove all Telegram accept buttons for booking {BookingCode}", code);
    }

    private Task<bool> RemoveBookingButtonAsync(TelegramBookingMessage message, CancellationToken cancellationToken) =>
        PostAsync("editMessageReplyMarkup", new { chat_id = message.ChatId, message_id = message.MessageId },
            cancellationToken);

    private async Task<bool> PostAsync(string method, object payload, CancellationToken cancellationToken)
    {
        using var json = await SendApiAsync(method, payload, cancellationToken);
        return json is not null;
    }

    private string Api(string method) => $"https://api.telegram.org/bot{_token}/{method}";
}
