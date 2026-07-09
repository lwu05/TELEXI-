using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Telexi.Models;
namespace Telexi.Controllers
{
    public class BookingController : Controller
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<BookingController> _logger;

        public BookingController(IConfiguration configuration, IHttpClientFactory httpClientFactory, ILogger<BookingController> logger)
        {
            _configuration = configuration;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        [HttpGet]
        public IActionResult Index()
        {
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create([FromBody] Booking model)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(new { message = "Dữ liệu cung cấp không hợp lệ.", errors = ModelState });
            }

            try
            {
                // Generate Booking Code
                model.BookingCode = "TX" + DateTime.Now.ToString("yyyyMMddHHmmss") + new Random().Next(100, 999);
                model.CreatedAt = DateTime.Now;

                // Validate phone number
                if (string.IsNullOrWhiteSpace(model.PhoneNumber) || model.PhoneNumber.Length < 9)
                {
                    return BadRequest(new { message = "Số điện thoại không hợp lệ." });
                }

                // Send Telegram Notification
                await SendTelegramNotificationAsync(model);

                _logger.LogInformation("Booking created successfully. Code: {BookingCode}, Phone: {PhoneNumber}", model.BookingCode, MaskPhoneNumber(model.PhoneNumber));

                return Ok(new { success = true, bookingCode = model.BookingCode, phoneNumber = model.PhoneNumber });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { message = "Đã xảy ra lỗi khi xử lý đặt xe của bạn.", error = ex.Message });
            }
        }

        private async Task SendTelegramNotificationAsync(Booking booking)
        {
            string timeType = booking.IsScheduled && booking.PickupTime.HasValue 
                ? $"ĐI LÚC {booking.PickupTime.Value:HH:mm dd/MM/yyyy}" 
                : "ĐI NGAY";
                
            string message = $@"🚨 CÓ KHÁCH ĐẶT XE MỚI 🚨
- Khách hàng: {DecodeHtmlText(booking.CustomerName)}
- SĐT: {DecodeHtmlText(booking.PhoneNumber)}
- Đón: {DecodeHtmlText(booking.PickupLocation)}
- Đến: {DecodeHtmlText(booking.DropoffLocation)}
- Loại xe: {GetVietnameseCarType(booking.ServiceType)}
- Quãng đường: {booking.DistanceKm:F2} km
- Tạm tính: {booking.EstimatedPrice:N0} VNĐ
- Thời gian: {timeType}";

            await ExecuteTelegramApiAsync(message);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SendMessage([FromBody] ContactMessageDto model)
        {
            if (string.IsNullOrWhiteSpace(model.Name) || string.IsNullOrWhiteSpace(model.Phone) || string.IsNullOrWhiteSpace(model.Message))
            {
                return BadRequest(new { success = false, message = "Vui lòng điền đầy đủ thông tin." });
            }

            try
            {
                string message = $@"📩 CÓ LỜI NHẮN MỚI 📩
- Khách hàng: {DecodeHtmlText(model.Name)}
- SĐT: {DecodeHtmlText(model.Phone)}
- Lời nhắn: {DecodeHtmlText(model.Message)}";

                bool success = await ExecuteTelegramApiAsync(message);
                if (!success)
                {
                    return StatusCode(500, new { success = false, message = "Không thể gửi tin nhắn qua Telegram." });
                }

                _logger.LogInformation("Contact message sent by Phone: {PhoneNumber}", MaskPhoneNumber(model.Phone));

                return Ok(new { success = true });
            }
            catch (Exception ex)
            {
                return StatusCode(500, new { success = false, message = "Đã xảy ra lỗi hệ thống.", error = ex.Message });
            }
        }

        private async Task<bool> ExecuteTelegramApiAsync(string message)
        {
            var botToken = _configuration["SiteSettings:TelegramBotToken"];
            var chatId = _configuration["SiteSettings:TelegramChatId"];
            
            if (string.IsNullOrEmpty(botToken) || string.IsNullOrEmpty(chatId)) return false;

            var telegramUrl = $"https://api.telegram.org/bot{botToken}/sendMessage";
            var payload = new
            {
                chat_id = chatId,
                text = message
            };

            var options = new JsonSerializerOptions 
            { 
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping 
            };
            var jsonPayload = JsonSerializer.Serialize(payload, options);
            var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

            try
            {
                var client = _httpClientFactory.CreateClient();
                var response = await client.PostAsync(telegramUrl, content);

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    _logger.LogError("Telegram API failed with status code {StatusCode}. Error: {ErrorContent}", response.StatusCode, errorContent);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An exception occurred while sending the Telegram notification.");
                return false;
            }
        }

        private string MaskPhoneNumber(string? phone)
        {
            if (string.IsNullOrWhiteSpace(phone) || phone.Length < 4) return "****";
            return phone.Substring(0, phone.Length - 4) + "****";
        }

        private string DecodeHtmlText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return System.Net.WebUtility.HtmlDecode(text);
        }

        private string GetVietnameseCarType(string? serviceType)
        {
            return serviceType switch
            {
                "4-seater" => "Xe 4 chỗ",
                "7-seater" => "Xe 7 chỗ",
                _ => serviceType ?? "Không xác định"
            };
        }
    }

    public class ContactMessageDto
    {
        public string? Name { get; set; }
        public string? Phone { get; set; }
        public string? Message { get; set; }
    }
}
