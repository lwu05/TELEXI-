using System.Globalization;
using System.Text.Json;
using Telexi.Models;

namespace Telexi.Services;

public sealed partial class TelegramNotifier
{
    private sealed record BotButton(string text, string callback_data);
    private static object Keyboard(IEnumerable<IEnumerable<BotButton>> rows) => new { inline_keyboard = rows };

    private static object DriverMenuKeyboard() => Keyboard([
        [new("🟢 Sẵn sàng", "avail:ready"), new("⏸ Đang bận", "avail:busy")],
        [new("🚕 Cuốc đang nhận", "mytrips")], [new("Giới thiệu tài xế 7 chỗ", "refmenu")]
    ]);

    private string DriverMenuText(DriverRecipient driver)
    {
        var held = _statuses.GetBusyDriverIds().Contains(driver.Id);
        var status = !driver.Active ? "Quản trị đang tạm dừng nhận đơn của bạn."
            : !driver.Available ? "Bạn đang bật Đang bận; bot không gửi cuốc mới."
            : held ? "Bạn đang có cuốc cần phục vụ; bot tạm ngừng gửi cuốc mới."
            : "Bạn đang sẵn sàng nhận cuốc.";
        return $"Telexi · {driver.Name}\n{status}\nDùng các nút bên dưới hoặc gửi /menu để mở lại.";
    }

    private static object TripKeyboard(string code, DriverAssignment assignment)
    {
        List<BotButton[]> rows = [];
        if (assignment.CompletedAt is not null) rows.Add([new("Mở menu tài xế", "menu")]);
        else if (assignment.PickedUpAt is not null) rows.Add([new("✅ Hoàn tất cả chuyến", "finish:" + code)]);
        else
        {
            if (assignment.ContactedAt is null) rows.Add([new("📞 Đã gọi khách", "called:" + code)]);
            rows.Add([new("Đến sau 5 phút", "eta5:" + code), new("10 phút", "eta10:" + code), new("15 phút", "eta15:" + code)]);
            rows.Add([new("🚕 Đã đón khách", "pickup:" + code)]);
            rows.Add([new("🚫 Không thể đón", "release:" + code)]);
        }
        return Keyboard(rows);
    }

    private static bool TryParseAcceptance(string action, out string code, out Guid? referralId)
    {
        code = "";
        referralId = null;
        var parts = action.Split(':');
        if (parts.Length == 2 && parts[0] == "accept" && BookingCode.IsValid(parts[1]))
        {
            code = parts[1];
            return true;
        }
        if (parts.Length == 3 && parts[0] == "take" && BookingCode.IsValid(parts[1])
            && Guid.TryParseExact(parts[2], "N", out var referral))
        {
            code = parts[1];
            referralId = referral;
            return true;
        }
        return false;
    }

    private DriverRecipient? CallbackDriver(JsonElement callback, out TelegramBookingMessage? clicked)
    {
        clicked = null;
        if (!callback.TryGetProperty("from", out var from) || from.ValueKind != JsonValueKind.Object
            || !from.TryGetProperty("id", out var fromId) || fromId.ValueKind != JsonValueKind.Number
            || !fromId.TryGetInt64(out var userId)
            || !callback.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("chat", out var chat) || chat.ValueKind != JsonValueKind.Object
            || !IsPrivateChat(chat, out var chatId) || chatId != userId.ToString(CultureInfo.InvariantCulture)) return null;
        if (message.TryGetProperty("message_id", out var messageId) && messageId.ValueKind == JsonValueKind.Number
            && messageId.TryGetInt32(out var id))
            clicked = new TelegramBookingMessage(chatId, id);
        return _drivers.GetAll().FirstOrDefault(item => item.ChatId == chatId);
    }

    private static bool IsMenuAction(string action) => action is "menu" or "mytrips" or "refmenu"
        || action.StartsWith("avail:", StringComparison.Ordinal) || action.StartsWith("refs:", StringComparison.Ordinal)
        || action.StartsWith("ref:", StringComparison.Ordinal) || action.StartsWith("trip:", StringComparison.Ordinal);

    private Task<bool> EditMenuAsync(DriverRecipient driver, TelegramBookingMessage? message,
        string text, object keyboard, CancellationToken cancellationToken) => message is null
        ? SendAsync(driver.ChatId, text, cancellationToken, keyboard)
        : PostAsync("editMessageText", new
        {
            chat_id = driver.ChatId, message_id = message.MessageId, text, reply_markup = keyboard
        }, cancellationToken);

    private async Task ProcessMenuCallbackAsync(JsonElement callback, string callbackId, string action,
        CancellationToken cancellationToken)
    {
        var driver = CallbackDriver(callback, out var clicked);
        var reply = driver is null ? "Hồ sơ chưa được quản trị xác minh." : "Đang cập nhật.";
        await PostAsync("answerCallbackQuery", new { callback_query_id = callbackId, text = reply }, cancellationToken);
        if (driver is null) return;
        if (action is "avail:ready" or "avail:busy")
        {
            _drivers.SetAvailability(driver.Id, action == "avail:ready");
            driver = _drivers.GetAll().Single(item => item.Id == driver.Id);
            await EditMenuAsync(driver, clicked, DriverMenuText(driver), DriverMenuKeyboard(), cancellationToken);
        }
        else if (action == "menu")
            await EditMenuAsync(driver, clicked, DriverMenuText(driver), DriverMenuKeyboard(), cancellationToken);
        else if (action == "mytrips")
        {
            var trips = _statuses.GetAllDispatchesForAdmin().Where(item => item.Value.Assignment?.DriverId == driver.Id
                && item.Value.Assignment.CompletedAt is null).OrderByDescending(item => item.Value.Assignment!.AcceptedAt)
                .Take(20).Select(item => new[] { new BotButton(item.Key, "trip:" + item.Key) }).ToList();
            trips.Add([new("← Menu tài xế", "menu")]);
            await EditMenuAsync(driver, clicked, trips.Count == 1 ? "Bạn chưa có cuốc đang nhận." : "Chọn cuốc để cập nhật:",
                Keyboard(trips), cancellationToken);
        }
        else if (action.StartsWith("trip:", StringComparison.Ordinal) && BookingCode.IsValid(action[5..]))
            await ShowDriverTripAsync(driver, action[5..], clicked, cancellationToken);
        else if (action == "refmenu")
        {
            if (!driver.Active) return;
            var rows = _statuses.GetOpenSevenSeatCodes().Select(code => new[] { new BotButton(code, "refs:" + code) }).ToList();
            rows.Add([new("← Menu tài xế", "menu")]);
            await EditMenuAsync(driver, clicked, rows.Count == 1 ? "Hiện chưa có yêu cầu 7 chỗ đang chờ."
                : "Chọn mã cuốc 7 chỗ cần giới thiệu. Việc giới thiệu không giữ cuốc.", Keyboard(rows), cancellationToken);
        }
        else if (action.StartsWith("refs:", StringComparison.Ordinal) && BookingCode.IsValid(action[5..]))
        {
            var code = action[5..];
            if (!driver.Active || !_statuses.IsOpenSevenSeat(code))
            {
                await EditMenuAsync(driver, clicked, "Cuốc này không còn chờ giới thiệu xe 7 chỗ.", DriverMenuKeyboard(), cancellationToken);
                return;
            }
            var busy = _statuses.GetBusyDriverIds();
            var previous = _statuses.GetDispatchesForAdmin([code])[code].PreviousAssignments.Select(item => item.DriverId).ToHashSet();
            var rows = _drivers.GetActive().Where(item => item.Id != driver.Id && !busy.Contains(item.Id)
                && !previous.Contains(item.Id) && DriverDispatchRules.CanServe("7-seater", item))
                .Select(item => new[] { new BotButton($"{item.Name} · {item.VehicleType}", $"ref:{code}:{item.Id:N}") }).ToList();
            rows.Add([new("← Menu tài xế", "menu")]);
            await EditMenuAsync(driver, clicked,
                $"Giới thiệu xe 7 chỗ cho {code}. Người chạy phải tự bấm nhận.\n"
                + (rows.Count == 1 ? "Chưa có xe 7 chỗ đã đăng ký đang sẵn sàng. Hãy liên hệ chủ xe để điều phối.\n" : "")
                + "Người chưa đăng ký cần liên hệ chủ xe để xác minh trước; không chuyển thông tin khách cho người chưa được duyệt.",
                Keyboard(rows), cancellationToken);
        }
        else if (action.StartsWith("ref:", StringComparison.Ordinal))
            await SendReferralAsync(driver, clicked, action, cancellationToken);
    }

    private async Task SendReferralAsync(DriverRecipient source, TelegramBookingMessage? clicked, string action,
        CancellationToken cancellationToken)
    {
        var parts = action.Split(':');
        if (parts.Length != 3 || !BookingCode.IsValid(parts[1]) || !Guid.TryParseExact(parts[2], "N", out var targetId)) return;
        var target = _drivers.GetAll().FirstOrDefault(item => item.Id == targetId);
        if (target is null) return;
        var (result, referral) = _statuses.TryCreateReferral(parts[1], source, target);
        var sent = false;
        if (referral is not null && referral.InvitedAt is null
            && result is DispatchActionResult.Updated or DispatchActionResult.AlreadyDone)
        {
            var booking = await _bookings.FindByCodeAsync(parts[1], cancellationToken);
            if (booking is not null)
            {
                var invitation = await SendBookableAsync(target.ChatId,
                    $"{referral.SourceName} giới thiệu cuốc {booking.Code} · xe 7 chỗ.\nĐón: {booking.PickupLocation}\nĐến: {booking.DropoffLocation}\nThời gian: {booking.PickupTime?.ToOffset(TimeSpan.FromHours(7)).ToString("HH:mm dd/MM/yyyy") ?? "Đi ngay"}\nBạn phải tự nhận cuốc; giá và giờ đón cần xác nhận với khách. Việc giới thiệu chưa giữ cuốc.",
                    booking.Code, cancellationToken, acceptance: $"take:{booking.Code}:{referral.Id:N}");
                sent = invitation.Sent;
                if (sent)
                {
                    _statuses.MarkReferralInvited(booking.Code, referral.Id);
                    if (invitation.MessageId is { } messageId)
                        await RememberMessagesAsync(booking.Code, [new TelegramBookingMessage(target.ChatId, messageId)], cancellationToken);
                }
            }
        }
        var text = sent ? $"Đã mời {target.Name} tự nhận cuốc {parts[1]}. Cuốc vẫn mở cho người phù hợp nhận trước."
            : referral?.InvitedAt is not null ? "Tài xế này đã được mời. Cuốc chưa được giữ hay nhận thay."
            : result == DispatchActionResult.DriverBusy ? "Tài xế này đang bận. Hãy chọn người khác."
            : referral is not null ? "Chưa gửi được lời mời. Bạn có thể chọn lại để thử hoặc liên hệ chủ xe."
            : "Cuốc đã đóng hoặc tài xế không còn phù hợp. Hãy kiểm tra lại.";
        await EditMenuAsync(source, clicked, text, DriverMenuKeyboard(), cancellationToken);
    }

    private async Task ShowDriverTripAsync(DriverRecipient driver, string code, TelegramBookingMessage? message,
        CancellationToken cancellationToken)
    {
        var assignment = _statuses.GetDispatchesForAdmin([code]).GetValueOrDefault(code)?.Assignment;
        if (assignment?.DriverId != driver.Id) return;
        var booking = await _bookings.FindByCodeAsync(code, cancellationToken);
        if (booking is null) return;
        var stage = assignment.CompletedAt is not null ? "ĐÃ BÁO HOÀN TẤT CẢ CHUYẾN"
            : assignment.PickedUpAt is not null ? "ĐÃ BÁO ĐÓN KHÁCH"
            : assignment.ArrivingAt is { } eta ? $"DỰ KIẾN ĐẾN {eta.ToOffset(TimeSpan.FromHours(7)):HH:mm}"
            : assignment.ContactedAt is not null ? "ĐÃ BÁO GỌI KHÁCH" : "ĐÃ NHẬN · CẦN GỌI KHÁCH";
        var text = stage + "\n" + FormatBooking(booking)
            + (booking.IsRoundTrip ? "\nChỉ bấm Hoàn tất sau khi xong cả lượt đi và lượt về." : "");
        var entities = new[] { new { type = "phone_number", offset = text.IndexOf(booking.PhoneNumber, StringComparison.Ordinal), length = booking.PhoneNumber.Length } };
        object payload = message is null
            ? new { chat_id = driver.ChatId, text, entities, reply_markup = TripKeyboard(code, assignment) }
            : new { chat_id = driver.ChatId, message_id = message.MessageId, text, entities, reply_markup = TripKeyboard(code, assignment) };
        if (!await PostAsync(message is null ? "sendMessage" : "editMessageText", payload, cancellationToken))
            _logger.LogWarning("Driver trip controls could not be shown for booking {BookingCode}", code);
    }

    public async Task NotifyCustomerCancellationAsync(string code, CancellationToken cancellationToken)
    {
        await RemoveBookingButtonsAsync(code, _statuses.GetDriverMessages(code), cancellationToken);
        if (!await SendAsync(_chatId, $"Khách đã hủy yêu cầu {code} trước khi có tài xế nhận. Cuốc đã đóng.", cancellationToken))
            _logger.LogWarning("Customer cancellation notification failed for booking {BookingCode}", code);
    }
}
