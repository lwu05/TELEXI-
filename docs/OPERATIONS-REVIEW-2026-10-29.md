# Rà soát Telexi trước vận hành — 29/10/2026

Phạm vi: controllers, DTO, khởi động/cấu hình bảo mật, kho mã hóa, luồng Telegram và trạng thái chuyến, tính giá/bản đồ, Razor, JavaScript, đóng gói và bộ kiểm thử. Mọi đơn kiểm thử sử dụng kho tạm và Telegram giả; không tạo cuốc cho tài xế thật. Đây là kiểm tra code và môi trường local, chưa phải đánh giá máy chủ production hoặc chứng nhận không còn lỗ hổng.

**Cập nhật 30/10:** đã cài runtime 10.0.14 tại máy phát triển và bổ sung hàng đợi bền vững cho thông báo ban đầu. Các nhận xét “chưa nâng runtime/chưa có outbox ban đầu” bên dưới là ảnh chụp tại thời điểm rà soát 29/10; xem [trạng thái mới và kế hoạch thử thật](GO-LIVE-2026-10-30.md).

## Các vấn đề đã khắc phục

| Mức ảnh hưởng | Vấn đề | Thay đổi |
| --- | --- | --- |
| Cao | Hai tiến trình có thể giữ hai bản trạng thái trong RAM và cùng nhận một cuốc | Khóa độc quyền thư mục dữ liệu ngay khi khởi động; tiến trình thứ hai bị chặn. Cùng một instance vẫn dùng khóa giao dịch trạng thái để chọn một người nhận. |
| Cao | Runtime đang cài là .NET/ASP.NET Core 10.0.5, thấp hơn bản vá hiện hành | Production yêu cầu cả hai runtime từ 10.0.14, cấu hình mật khẩu quản trị và danh sách host cụ thể. Chưa nâng runtime hệ thống trong đợt sửa code này. |
| Cao | Mỗi thao tác tài xế mã hóa/ghi lại toàn bộ lịch sử trạng thái | Mỗi cuốc có một file AES-GCM thay thế nguyên tử, flush trước khi cập nhật RAM. Đọc được snapshot cũ; bản ghi mới và dấu xóa có ưu tiên khi khởi động lại. |
| Cao | Đọc lịch sử/tra cứu mã đơn giữ khóa chặn ghi và giải mã lại dữ liệu nhiều lần | Lịch sử đọc một mốc dữ liệu đã ghi xong mà không giữ khóa ghi; tra cứu mã dùng chỉ mục offset/độ dài, chỉ giải mã bản ghi cần lấy. Chỉ mục không giữ họ tên/điện thoại/địa chỉ. |
| Trung bình | Chỉ chặn theo IP; nhiều nguồn vẫn có thể cùng gây tải lên đăng nhập, Telegram và bản đồ | Bổ sung giới hạn đồng thời theo nhóm tác vụ, hàng chờ Telegram hữu hạn và thông báo 429 có Retry-After. Không thay thế bảo vệ DDoS ở reverse proxy/nhà cung cấp. |
| Trung bình | Bản đồ bị gọi lặp khi cùng tuyến chưa có cache | Gộp tải thành công cùng tuyến bằng số khóa cố định; giữ cache tối đa 8 MB; hủy tác vụ không làm kẹt người chờ. |
| Trung bình | Telegram chỉ nhìn HTTP status, bỏ qua `ok=false` và giới hạn gửi | Kiểm tra kết quả API; thử lại một lần với 429/retry_after ngắn; giới hạn kết nối và tốc độ. Không tự gửi lại khi lỗi mạng có thể đã giao tin. |
| Trung bình | Trang danh sách tài xế chưa áp dụng chống cache đầy đủ | Toàn bộ controller quản trị dùng no-store; dữ liệu bản đồ cũng không được cache HTTP. |
| Trung bình | Nội dung quá dung lượng có thể thành lỗi 500; tuyến có hai proof và địa chỉ dài dễ vượt 2 KB | Giữ đúng status lỗi HTTP, tăng riêng tuyến lên 8 KB; tìm địa chỉ vẫn 2 KB. Kiểm tra ModelState, thời gian tuyến, độ sâu JSON và kích thước form. |
| Trung bình | Mã gửi trùng chỉ giữ trong RAM; mất dấu khi khởi động lại | Trần 10.000 yêu cầu trong cửa sổ 24 giờ; lưu ID, fingerprint và token cùng bản ghi đơn mã hóa, nạp trước khi mở HTTP. Gửi lại cùng nội dung trả đúng đơn/token cũ; nội dung khác bị chặn. Đơn cũ chưa có dấu này vẫn đọc được. |
| Cao | Cuốc đặt trước nhiều ngày hết hạn nhận sau 24 giờ từ lúc tạo | Thống nhất hạn nhận, giới thiệu và nhắc điều phối theo mốc muộn hơn giữa giờ đón và lúc giao lại. Bộ lọc Cần xử lý bao gồm các cuốc hẹn giờ còn hiệu lực. |
| Trung bình | Hàng chờ Telegram có thể tăng sau khi lấy token tốc độ, trả lời nút bấm phải chờ gửi hàng loạt | Giới hạn đồng thời trước khi lấy token tốc độ: 8 tác vụ + 128 chờ, 20 lượt/giây. Callback có riêng 2 tác vụ + 16 chờ, 4 lượt/giây. |
| Trung bình | Mất vị trí đọc cập nhật bot sau restart; dữ liệu JSON sai kiểu có thể làm dừng bot | Lưu checkpoint mã hóa sau mỗi update; kiểm tra kiểu dữ liệu, bỏ update lặp. Giới hạn riêng lệnh của người chưa đăng ký, không chiếm phần của tài xế. |
| Trung bình | Mở xe 7 chỗ có thể tự gửi lại sau phản hồi mạng không rõ | Ghi nhận người dự định gửi trước API. Sau restart/lỗi không rõ, không tự gửi lại cho người đó; cảnh báo 5 phút và điều phối thủ công vẫn cần thiết. Chỉ mở lại thử gửi khi biết rõ chưa gửi do hàng chờ nội bộ đầy hoặc 429 ngắn. |
| Trung bình | Kết quả địa điểm cũ có thể ghi đè lựa chọn mới | Hủy tác vụ và kiểm tra phiên bản khi chọn nhanh, gõ tay, hoán đổi điểm hoặc reset. Tuyến cũ không được ghi đè tuyến hiện tại. |
| Trải nghiệm | Refresh mất theo dõi; mất mạng xóa thông báo tài xế; bấm nút mobile có thể gửi lặp | Giữ mã theo dõi trong phiên tab; chống hai lần submit; timeout cả phần đọc phản hồi; backoff khi lỗi; giữ thông tin tài xế đã xác nhận. Gửi form liên hệ không làm thay đổi giờ hẹn của form đặt xe. |
| Trải nghiệm | `asp-append-version` trong Razor chưa được xử lý vì thiếu Tag Helpers | Bật đúng Link/Script Tag Helpers; CSS/JS có hash phiên bản và cache tài nguyên phù hợp. |
| Bảo vệ dữ liệu | Thư mục khóa tạo trước khi kiểm tra đường dẫn; gói publish thiếu loại trừ dữ liệu rõ ràng | Dùng chung kiểm tra đường dẫn trước khi tạo khóa; loại App_Data, file mã hóa, chứng chỉ và .env khỏi publish; xóa buffer plaintext sau mã hóa/giải mã. |

Các lớp bảo vệ cũ vẫn được giữ: antiforgery, xác thực cookie quản trị, server tạo mã/thời gian/giá/quãng đường, proof tọa độ, HTTPS, CSP, mã hóa AES-GCM và giới hạn gửi đơn. Phần chuẩn hóa tiếng Việt được áp dụng cả đầu vào và chứng thực địa chỉ.

## Kết quả kiểm tra

- `dotnet build --no-restore`: thành công, không warning/error.
- SecurityTests: luồng 4/7 chỗ, giới thiệu, tự nhận, bận/sẵn sàng, ETA/đón/hoàn tất, hủy/giao lại, token, mã hóa, dữ liệu cũ và lỗi mạng đều qua. Thêm 32 yêu cầu tạo đơn đồng thời, 16 lần gửi trùng chỉ tạo một đơn/một thông báo, 32 tài xế tranh cùng cuốc chỉ có một người thắng.
- PricingTests: các mốc giá, tuyến cố định, phụ phí, khứ hồi và thiếu dữ liệu qua.
- PerformanceTests: cache tải trùng 64 tác vụ chỉ gọi provider một lần; khôi phục khi tác vụ đầu bị hủy; đọc/ghi kho tạm và nhận cuốc đồng thời qua.
- Các kiểm thử JavaScript: mạng chậm, thao tác nhanh, tải lại trang, reset, giờ Việt Nam, qua nửa đêm và giờ về theo tuyến đều qua.
- `python scripts/verify_ui.py`: Edge headless với HTML Razor và tài nguyên local, 12 cảnh ở 360/768/1280px. Không tràn ngang, không ghi nhận lỗi JavaScript/tải tài nguyên, icon và mô tả bốn bước thẳng hàng; hai cột khớp mép ở desktop. Đã xem ảnh chụp. Chưa thay thế kiểm tra thao tác native trên điện thoại thật.
- `python scripts/verify_http.py`: HTTPS local, cookie/token antiforgery, đăng nhập, no-store, HTML encoding, tệp riêng tư 404, tài nguyên 200, body lớn 413, rate limit 429/Retry-After, không lộ bí mật/stack trace trong các lỗi đã thử.
- Publish thử vào thư mục tạm: 236 file, không có App_Data, `.enc`, `.pfx`, `.p12` hoặc `.env` trong gói. Chưa triển khai lên máy chủ.
- Không tìm thấy mẫu Telegram token, AWS access key hoặc private key trong nguồn hiện tại và một commit Git hiện có. Đây là quét theo mẫu, không chứng minh mọi loại bí mật đều vắng mặt.
- Không có NuGet PackageReference trực tiếp/gián tiếp được `dotnet list package` liệt kê; runtime .NET vẫn cần cập nhật bảo mật.

Số đo của một lần chạy local, bản Debug, dữ liệu giả:

| Kịch bản | Kết quả |
| --- | --- |
| Tạo 2.000 đơn + trạng thái mã hóa, flush ổ đĩa | 7.900 ms |
| Lập chỉ mục lần đầu cho 2.000 đơn | 100,9 ms |
| 1.000 tra cứu file + trạng thái, 32 tác vụ đồng thời | 44,9 ms tổng; p95 0,6 ms |
| Quét lịch sử quản trị 2.000 đơn | 113,6 ms |
| 32 lượt tranh nhận của một tài xế trên nhiều cuốc | 18,9 ms; một lượt thắng |
| Working set tiến trình kiểm thử kho | Khoảng 49,4 MB |
| 120 HTTP tra cứu mã không tồn tại, 32 tác vụ đồng thời | p95 50,2 ms; tối đa 54,7 ms; không 5xx |

Các số này **không phải cam kết số khách thực tế**. Kịch bản HTTP chủ yếu kiểm tra đường đọc/trả lỗi; kịch bản tạo đơn dùng Telegram giả. Chưa bao gồm độ trễ VietMap/Telegram thật, tốc độ ổ đĩa/VPS, TLS/proxy production hoặc giờ cao điểm. Giới hạn đồng thời sẽ trả 429 khi quá tải thay vì cố xử lý không giới hạn.

## Việc cần hoàn tất trước khi public

1. Nâng .NET và ASP.NET Core lên 10.0.14 hoặc bản vá .NET 10 mới hơn, rồi kiểm thử lại trên máy chủ. Nguồn Microsoft ngày rà soát ghi 10.0.14 phát hành 25/10/2026 và có cập nhật bảo mật: [release metadata chính thức](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/10.0/releases.json).
2. Cấu hình Production, HTTPS/chứng chỉ hợp lệ, host thật, proxy tin cậy, dữ liệu bền vững ngoài web root và quyền đọc/ghi chỉ cho tài khoản dịch vụ. Không dùng thư mục đồng bộ OneDrive cho dữ liệu vận hành. Giữ một instance và một bot poller. Kiểm tra log reverse proxy không ghi thông tin tìm kiếm/địa chỉ/số điện thoại hoặc API key.
3. Sao lưu nhất quán **toàn bộ** thư mục dữ liệu riêng, bao gồm `booking-statuses/`, snapshot cũ nếu có và `antiforgery-keys/`; khóa AES lưu riêng. Dừng app hoặc dùng snapshot ổ đĩa khi sao lưu; thử phục hồi. Không chạy binary cũ với kho trạng thái mới.
4. Thử với tài khoản tài xế thật: ưu tiên 4 chỗ, mở 7 chỗ, tranh nhận, giao lại, gọi khách và Telegram bị chặn. Kiểm tra quyền vị trí trên điện thoại và màn hình 360/768/1280px trong trình duyệt thật. Chưa thực hiện những bước thật này trong lần kiểm thử cô lập.
5. Hoàn tất thời hạn giữ/xóa dữ liệu và quy trình xử lý đơn chưa có xe, tài xế không gọi, hoặc bot mất kết nối. Website không tự gọi điện cho quản trị.

## Giới hạn kiến trúc còn lại

- Kho file chỉ dành cho một instance. Tìm kiếm/thống kê quản trị vẫn O(n); trạng thái và chỉ mục tăng theo số đơn. Cần cơ sở dữ liệu có giao dịch/chỉ mục khi lịch sử lớn hoặc muốn nhiều instance. Không lấy kết quả local để quảng cáo khả năng phục vụ hàng nghìn đơn đồng thời.
- Dấu chống gửi trùng 24 giờ đã bền vững với đơn mới và được lưu trong cùng bản ghi đơn; khởi động cần quét lịch sử một lần để nạp dấu và chỉ mục. Mở lại form với ID khác vẫn tạo yêu cầu mới. Chưa có giao dịch chung gắn lưu đơn, trạng thái và thông báo ban đầu; dừng máy giữa các bước vẫn cần đối soát. Hướng nâng cấp tiếp theo là outbox giao dịch theo người nhận. Hiện có lịch mở nhóm 7 chỗ, cảnh báo sau 5 phút, bảng Cần xử lý và hướng dẫn hotline.
- Telegram có giới hạn dịch vụ và chứa thông tin khách ở dạng tin nhắn. Bộ giới hạn gửi mới không đảm bảo Telegram luôn nhận tin; khi bot lỗi cần điều phối thủ công. [Telegram Bots FAQ](https://core.telegram.org/bots/faq#my-bot-is-hitting-limits-how-do-i-avoid-this).
- Rate limiting ứng dụng không thay thế chống DDoS tại hạ tầng. Cần đo lại giới hạn trên máy chủ thực tế trước khi tăng lưu lượng. [ASP.NET Core rate limiting](https://learn.microsoft.com/en-us/aspnet/core/performance/rate-limit?view=aspnetcore-10.0).
- ETA, đã gọi, đã đón, hoàn tất là tài xế tự báo. Việc kiểm tra lịch chồng nhau của nhiều chuyến hẹn giờ chưa được tự động tối ưu.

## Giao diện và giờ đón

- Thay glyph chữ bằng bộ SVG cục bộ đồng bộ cho lợi ích, tiến trình và lựa chọn thời gian. Căn số bước, icon, tiêu đề và mô tả theo cùng hàng; mobile chia 2 × 2. Hai cột form/bản đồ/quy trình khớp mép; header nền đặc tránh chữ phía sau chồng lên menu.
- Chọn ngày và giờ/phút riêng, có Sau 30 phút / Sau 1 giờ / Ngày mai, tóm tắt bằng tiếng Việt. Dùng UTC+7 rõ ràng khi tạo payload và hiển thị xác nhận. Bỏ giờ hẹn/giờ về sẽ xóa giá trị ẩn và tắt trường bắt buộc tương ứng.
- Giờ về là tùy chọn. Cả trình duyệt và máy chủ kiểm tra mốc tối thiểu; máy chủ dùng thời gian lượt đi từ tuyến tự xác minh, không nhận thời gian do khách tự khai.
- Thay dòng nhắc kỹ thuật trong bảng giá bằng thông báo dành cho khách. Không thêm giá mẫu hoặc thư viện giao diện.
- Không nâng runtime hoặc triển khai public trong đợt này. Nguồn cập nhật runtime: [Microsoft .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Cơ chế update ID ngẫu nhiên sau thời gian không hoạt động: [Telegram Update](https://core.telegram.org/bots/api#update).

## Nhóm file chính

- Khởi động/bảo mật: `Program.cs`, `Services/PrivateDataDirectory.cs`, `Services/ProductionConfiguration.cs`, `Telexi.csproj`.
- Lưu dữ liệu: `Services/EncryptedFile.cs`, `EncryptedBookingStore.cs`, `EncryptedBookingStatusStore.cs`, `EncryptedDriverStore.cs`, `BookingSubmissionGuard.cs`.
- API/bản đồ/Telegram: `Controllers/BookingController.cs`, `AdminController.cs`, `MapsController.cs`, `Services/RouteCache.cs`, `VietmapClient.cs`, `VerifiedMapPoint.cs`, `InputRules.cs`, `TelegramNotifier.cs`, `TelegramApi.cs`.
- Trải nghiệm: `wwwroot/js/site.js`, `wwwroot/js/map.js`, `Views/_ViewImports.cshtml`, `Views/Booking/Privacy.cshtml`, `Models/AdminModels.cs`.
- Kiểm tra/tài liệu: `tests/`, `scripts/verify_http.py`, `README.md`, báo cáo này.
