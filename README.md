# Telexi

Website đặt xe 4 chỗ và 7 chỗ tại Quảng Ngãi, xây dựng bằng ASP.NET Core 10 MVC. Khách gửi yêu cầu trên website, tài xế nhận cuốc qua Telegram và gọi điện để xác nhận chuyến, giờ đón và giá.

Website không thu tiền trực tuyến. Giá hiển thị, khi đã cấu hình bảng giá, chỉ là giá tham khảo.

## Tính năng

| Khách hàng | Tài xế trên Telegram | Quản trị |
| --- | --- | --- |
| Đặt xe đi ngay, hẹn giờ, một chiều hoặc khứ hồi | Bật Sẵn sàng / Đang bận, nhận hoặc trả cuốc | Quản lý hồ sơ, xe và quyền nhận đơn |
| Tìm địa chỉ, dùng vị trí hiện tại, xem tuyến và km | Báo đã gọi, giờ đến, đã đón và hoàn tất | Tìm kiếm, lọc trạng thái, sắp xếp lịch sử đơn |
| Theo dõi tài xế, xe, biển số và tiến độ chuyến | Giới thiệu tài xế 7 chỗ đã đăng ký | Thống kê theo tài xế, cảnh báo điều phối |
| Hủy yêu cầu khi chưa có người nhận | Mở lại cuốc đang nhận từ menu bot | Kiểm tra và xử lý thông báo Telegram lỗi |

## 1. Cài đặt và chạy

### Yêu cầu

- **.NET SDK 10**; kiểm tra Production hiện yêu cầu .NET và ASP.NET Core tối thiểu **10.0.14**.
- Bot Telegram và chat ID người điều phối để thử luồng gửi/nhận cuốc thật.
- VietMap API key để tìm địa chỉ và tính tuyến. Khách vẫn có thể nhập địa chỉ bằng tay nếu bản đồ không khả dụng.
- Node.js, Python 3 và Microsoft Edge trên Windows chỉ cần cho các kiểm thử tương ứng.

Chạy các lệnh bằng **PowerShell tại thư mục chứa `Telexi.csproj`**.

### Chuẩn bị lần đầu

```powershell
dotnet restore
dotnet dev-certs https --trust
```
Chứng chỉ development chỉ dùng tại máy phát triển; máy chủ cần chứng chỉ TLS riêng.
Tạo khóa mã hóa **một lần khi thiết lập kho dữ liệu mới**:

```powershell
$keyBytes = New-Object byte[] 32
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($keyBytes) } finally { $rng.Dispose() }
$dataKey = [Convert]::ToBase64String($keyBytes)
dotnet user-secrets set "Security:DataKey" $dataKey
```

**Không tạo lại khóa nếu đã có dữ liệu cần giữ.** Khi chuyển máy hoặc phục hồi, dùng khóa cũ. Mất khóa sẽ không thể giải mã đơn; sao lưu khóa riêng khỏi dữ liệu.

Thay các giá trị mẫu bằng cấu hình của bạn:

```powershell
dotnet user-secrets set "SiteSettings:TelegramBotToken" "BOT_TOKEN_CUA_BAN"
dotnet user-secrets set "SiteSettings:TelegramChatId" "CHAT_ID_DIEU_PHOI"
dotnet user-secrets set "SiteSettings:VietmapApiKey" "VIETMAP_KEY_CUA_BAN"
.\scripts\SetAdminPassword.ps1
```

Script hỏi mật khẩu quản trị tại terminal và lưu hash PBKDF2 vào User Secrets. Không ghi token, khóa hoặc mật khẩu vào mã nguồn hay Git.

### Bật và tắt

**Chạy với HTTPS — nên dùng khi thử vị trí hiện tại:**

```powershell
dotnet run --launch-profile https
```

| Trang | Địa chỉ cục bộ |
| --- | --- |
| Đặt xe | https://localhost:7298 |
| Quản lý tài xế | https://localhost:7298/admin |
| Lịch sử đơn hàng | https://localhost:7298/admin/bookings |

Lệnh ngắn `dotnet run` dùng profile HTTP mặc định tại `http://localhost:5217`. Khi dùng profile này, mở trang quản trị trên cùng địa chỉ HTTP.

**Tắt:** nhấn `Ctrl+C` trong terminal đang chạy. Website và bot của tiến trình đó cùng dừng; dữ liệu đã lưu vẫn còn. **Bật lại:** chạy lại lệnh trên, không tạo lại khóa. Sau khi đổi User Secrets, khởi động lại ứng dụng.

## 2. Quản trị và luồng tài xế

### Đăng ký tài xế

1. Tài xế mở chat riêng với bot và gửi `/start`.
2. Đăng nhập `/admin`, chọn **Tìm chat gần đây** hoặc nhập chat ID thủ công.
3. Xác minh đúng người; nhập tên, số điện thoại, nhóm xe 4/7 chỗ, loại xe và biển số.
4. Bấm **Gửi thử**, bật quyền nhận đơn. Tài xế dùng `/start` hoặc `/menu` để chọn **Sẵn sàng**.

Bot dùng `getUpdates`: chỉ chạy **một tiến trình đọc cập nhật cho cùng bot**, không dùng đồng thời webhook. Sau khi ứng dụng khởi động lại, tài xế có thể cần gửi lại `/start` để xuất hiện trong danh sách chat gần đây.

### Phân phối và nhận cuốc

| Yêu cầu | Quy tắc |
| --- | --- |
| Xe 4 chỗ | Ưu tiên tài xế 4 chỗ đủ điều kiện trong 30 giây đầu, sau đó mở thêm cho xe 7 chỗ. Tác vụ kiểm tra mỗi 5 giây nên thông báo thường đến sau khoảng 30–35 giây, tùy mạng. |
| Không có tài xế 4 chỗ phù hợp | Mở cho xe 7 chỗ ngay. Nếu toàn bộ thông báo ban đầu đến xe 4 chỗ thất bại, mở nhóm 7 chỗ ở lần kiểm tra kế tiếp. |
| Xe 7 chỗ | Chỉ tài xế 7 chỗ được nhận; xe 4 chỗ bị chặn ở máy chủ, kể cả dùng nút cũ. |
| Nhiều người bấm nhận | Người đầu tiên được máy chủ ghi nhận nhận cuốc. Nút còn lại được gỡ khi có thể hoặc báo cuốc đã được nhận. |

Người điều phối nhận thông báo qua hàng đợi. Tài xế **Đang bận**, bị quản trị tạm dừng hoặc thiếu hồ sơ không được nhận đơn mới. Chọn Sẵn sàng không ghi đè việc quản trị tạm dừng.

Sau khi nhận, tài xế gọi khách rồi bấm **Đã gọi khách**; có thể báo **Đến sau 5/10/15 phút → Đã đón khách → Hoàn tất cả chuyến**. Đây là mốc tự báo, không phải bằng chứng cuộc gọi hoặc dữ liệu GPS. Không thể hoàn tất trước khi đã đón hoặc trả cuốc sau khi đã đón.

- **Không thể đón:** giao lại cho các tài xế phù hợp khác, loại những người đã trả cuốc đó.
- **Giới thiệu tài xế 7 chỗ:** mời riêng người đã đăng ký, đủ điều kiện. Người được mời phải tự nhận; giới thiệu không giữ cuốc. Quản trị lưu người giới thiệu và người nhận; khách thấy người thực sự chạy. Người chưa đăng ký phải được xác minh trước khi nhận thông tin khách.
- **Quá 5 phút chưa có xe hoặc chưa báo gọi:** bot cảnh báo người điều phối qua Telegram để gọi khách và sắp xếp xe. Hệ thống không tự gọi điện thoại.
- **Hủy yêu cầu:** khách chỉ tự hủy khi chưa có tài xế nhận; sau đó cần liên hệ tài xế/hotline. Hủy giữ lịch sử, không xóa dữ liệu.

Cuốc đi ngay giữ tài xế tới khi hoàn tất hoặc trả cuốc. Cuốc hẹn giờ giữ tài xế từ 30 phút trước giờ đón hoặc khi đã báo đón. Hệ thống chưa tự tối ưu lịch nhiều chuyến tương lai; tài xế cần kiểm tra lịch trước khi nhận.

### Hẹn giờ, khứ hồi và lịch sử

- Giờ luôn hiểu theo **giờ Việt Nam (UTC+7)**. Hẹn đón trong khoảng 5 phút tới 30 ngày.
- Khứ hồi trở về điểm đón ban đầu. Giờ về không bắt buộc; nếu chọn, phải sau giờ đón ít nhất 30 phút và không sớm hơn thời gian đến nơi theo tuyến máy chủ tính được.
- Máy chủ tính riêng tuyến đi và về rồi cộng hai quãng đường. Thiếu tuyến về thì không tự nhân đôi km hoặc hiển thị giá tham khảo. Thời gian cạnh bản đồ là thời gian lượt đi.
- Với khứ hồi, chỉ bấm **Hoàn tất cả chuyến** sau cả lượt đi và lượt về.
- `/admin/bookings` có 20 đơn/trang, tìm toàn lịch sử theo mã, khách, số điện thoại, địa chỉ, tài xế, xe, biển số và người giới thiệu; có sắp xếp mới/cũ và lọc **Cần xử lý**.
- **Đã nhận** chỉ xác nhận nhận cuốc. Tổng km dự kiến không phải km thực chạy và có thể gồm đơn đã hủy; đơn thiếu dữ liệu tuyến không được cộng vào tổng.

## 3. Cấu hình bảng giá

[`pricing.config.json`](pricing.config.json) là nguồn cấu hình giá. **Hiện chưa có giá thật**: các giá trị là `null`, website hiển thị “Đang cập nhật” hoặc “Liên hệ để báo giá”.

Khi có bảng giá chính thức, cấu hình `Pricing:Vehicles`, các bậc `Tiers`, `EstimateMarginPercent`, `FixedRoutes` và `Pricing:Notice`. Đơn vị là **đồng và km**; `UpToKm: null` là bậc cuối không giới hạn.

Giá tham khảo dùng tuyến do máy chủ xác minh. Phụ phí khứ hồi `RoundTripPercent` tính trên giá lượt đi, không mặc định lấy tổng km nhân đơn giá. Phí cầu đường và giá cuối cùng được thống nhất qua điện thoại. Không dùng giá mẫu trong kiểm thử làm giá công khai.

## 4. Bảo mật và dữ liệu cá nhân

- Đơn và hồ sơ tài xế lưu bằng **AES-256-GCM**, mặc định trong `App_Data/`; khóa nằm ngoài mã nguồn.
- Form/API kiểm tra dữ liệu phía máy chủ, dùng antiforgery và giới hạn yêu cầu. Không tin giá, km, mã đơn hoặc thời điểm do trình duyệt tự gửi.
- Quản trị yêu cầu đăng nhập, không cache dữ liệu cá nhân qua HTTP. Theo dõi đơn công khai cần mã theo dõi ngẫu nhiên riêng.
- Không ghi tên, địa chỉ, số điện thoại hoặc nội dung tin nhắn vào log; mã đơn có thể xuất hiện để điều tra lỗi.
- VietMap API key không đưa vào trình duyệt. Máy chủ gửi địa chỉ/tọa độ tới VietMap; trình duyệt tải vùng bản đồ từ OpenStreetMap khi dùng bản đồ.
- **Telegram nhận thông tin khách dạng tin nhắn** qua HTTPS, không phải mã hóa đầu cuối. Chỉ cấp quyền cho người cần xử lý chuyến, bảo vệ tài khoản Telegram và quy định thời hạn lưu/xóa tin nhắn.

Trước khi vận hành, rà soát trang `/Booking/Privacy` và thống nhất chính sách lưu/xóa dữ liệu thực tế. Mã hóa kho dữ liệu không thay thế việc kiểm soát quyền trên máy chủ hoặc trong Telegram.

## 5. Triển khai

### Cấu hình máy chủ

Dùng môi trường `Production`, HTTPS hợp lệ và runtime được cập nhật. Kiểm tra khởi động Production yêu cầu .NET/ASP.NET Core từ **10.0.14**, mật khẩu quản trị và `AllowedHosts` cụ thể.

| Biến môi trường | Mục đích |
| --- | --- |
| `ASPNETCORE_ENVIRONMENT` | Đặt `Production` |
| `AllowedHosts` | Tên miền thật, ngăn bằng `;` nếu có nhiều tên; không dùng `*` |
| `Security__DataKey` | Khóa AES 32 byte dưới dạng Base64 |
| `Security__DataDirectory` | Thư mục dữ liệu bền vững ngoài web root/thư mục publish |
| `Admin__PasswordHash` | Hash mật khẩu quản trị |
| `SiteSettings__TelegramBotToken` | Token bot |
| `SiteSettings__TelegramChatId` | Chat người điều phối |
| `SiteSettings__VietmapApiKey` | Khóa VietMap nếu dùng bản đồ/tính tuyến |
| `Security__KnownProxies` | IP reverse proxy tin cậy, ngăn bằng `;` |
| `Security__CertificatePath`, `Security__CertificatePassword` | PFX có private key để bảo vệ khóa Data Protection trên Linux/macOS |

Trên Windows, khóa Data Protection trong `antiforgery-keys/` được DPAPI bảo vệ. Ứng dụng chỉ nhận forwarded headers từ proxy đã cấu hình, tối đa một bước chuyển tiếp.

Lấy hash cho máy chủ bằng `.\scripts\SetAdminPassword.ps1 -PrintHash`. Lệnh này **cũng cập nhật mật khẩu trong User Secrets cục bộ**. Giữ hash như bí mật và đặt vào `Admin__PasswordHash`.

Tạo gói triển khai:

```powershell
dotnet publish -c Release -o artifacts/publish
```

Chạy gói bằng trình quản lý dịch vụ phù hợp, cấu hình tự khởi động lại và HTTPS. Không dùng chứng chỉ development hoặc thư mục OneDrive đang đồng bộ cho dữ liệu vận hành.

### Giới hạn và xử lý gián đoạn

- **Chỉ một instance** với kho file hiện tại. Muốn chạy nhiều instance cần cơ sở dữ liệu có giao dịch, nhận cuốc nguyên tử và hàng đợi dùng chung.
- Ý định gửi thông báo ban đầu được lưu cùng đơn mã hóa trước khi trả HTTP; hàng đợi phục hồi sau khởi động lại. Đơn lịch sử không có cờ hàng đợi không bị phát lại.
- Chỉ tự thử lại khi biết chắc chưa gửi. Nếu không rõ Telegram đã nhận tin hay chưa, quản trị kiểm tra rồi chủ động gửi lại từ lịch sử. **Không bảo đảm gửi đúng một lần** khi mạng/máy gián đoạn: Telegram không cung cấp khóa chống trùng cho `sendMessage`.
- Hàng đợi này dành cho thông báo ban đầu. Giao lại, giới thiệu và cảnh báo vẫn có trường hợp cần kiểm tra thủ công.
- Giới hạn đồng thời mỗi instance: 8 tác vụ ghi web, 16 bản đồ, 2 đăng nhập, 4 quản trị và 128 yêu cầu công khai khác. Khi đầy, HTTP trả `429` kèm `Retry-After`; đây không phải cam kết số khách đồng thời.
- Tìm lịch sử còn quét kho file; bộ nhớ chỉ mục/trạng thái tăng theo số đơn. Cần đo tải, giám sát dung lượng và áp dụng chính sách lưu giữ trước khi mở rộng.

### Sao lưu và kiểm tra trước vận hành

1. Dừng ứng dụng hoặc dùng snapshot nhất quán để sao lưu **toàn bộ thư mục dữ liệu riêng**, gồm đơn, trạng thái, tài xế, checkpoint Telegram và `antiforgery-keys/`.
2. Sao lưu khóa AES/chứng chỉ riêng, giới hạn quyền file và thử phục hồi định kỳ. Không chạy binary cũ trên kho dữ liệu mới. Phục hồi khóa DPAPI trên Windows cần tính đến tài khoản/máy gốc.
3. Thử với tài xế thật: nhận đồng thời, hủy/giao lại, khứ hồi, khởi động lại và gián đoạn Telegram trên môi trường thử nghiệm được kiểm soát.
4. Kiểm tra TLS, proxy, quyền dữ liệu, giám sát lỗi và quy trình điều phối khi không có xe. Kiểm thử cục bộ chưa xác nhận máy chủ thật sẵn sàng vận hành.

Chi tiết: [runtime, hàng đợi và kiểm tra triển khai](docs/GO-LIVE-2026-10-30.md). [Báo cáo ngày 29/10/2026](docs/OPERATIONS-REVIEW-2026-10-29.md) là tài liệu lịch sử; cập nhật ngày 30/10 được ghi trong tài liệu mới hơn.

## 6. Kiểm thử

Chạy từ thư mục gốc. Các kiểm thử dùng dữ liệu tạm/bot giả; không tạo tải trên hệ thống đang phục vụ khách.

```powershell
dotnet restore
dotnet build --no-restore
dotnet run --project tests/SecurityTests/SecurityTests.csproj
dotnet run --project tests/PricingTests/PricingTests.csproj
dotnet run --project tests/PerformanceTests/PerformanceTests.csproj
node tests/browser-state.test.cjs
node tests/map-state.test.cjs
node tests/booking-time.test.cjs
python scripts/verify_http.py --production
python scripts/verify_ui.py
```

Kiểm thử HTTP dùng HTTPS localhost riêng, cần chứng chỉ development và quyền truy cập khóa; tắt Telegram/VietMap thật. Kiểm thử giao diện dùng Edge trên Windows, kiểm tra ở **360/768/1280px**, lưu kết quả trong `artifacts/ui-review/`.

Kiểm tra đọc trên tên miền thật, không gửi đơn hoặc tạo tải:

```powershell
python scripts/verify_server.py https://TEN-MIEN-THAT
```

Cập nhật runtime Windows x64: `.\scripts\UpdateRuntime.ps1` tải và kiểm tra chữ ký/mã băm bộ cài; thêm `-Install` để cài. Script không tự khởi động lại Windows.

## 7. Cấu trúc dự án

```text
Controllers/          HTTP endpoints và quản trị
Models/               DTO, mô hình dữ liệu và cấu hình
Services/             Nghiệp vụ, lưu trữ, Telegram, bản đồ và giá
Views/                Giao diện Razor MVC
wwwroot/              CSS, JavaScript, ảnh và font tự lưu trữ
Properties/           Profile chạy cục bộ
scripts/              Thiết lập mật khẩu, runtime và kiểm tra triển khai
tests/                Kiểm thử bảo mật, giá, tải và giao diện
docs/                 Báo cáo kỹ thuật và hướng dẫn kiểm tra vận hành
pricing.config.json   Cấu hình bảng giá
```

Giữ riêng DTO nhận HTTP, quy tắc nghiệp vụ và adapter hạ tầng: `EncryptedBookingStore` lưu dữ liệu, `TelegramNotifier` gửi thông báo. Tham khảo [Domain-Driven Hexagon](https://github.com/Sairyss/domain-driven-hexagon), áp dụng ở mức phù hợp với dự án nhỏ.

## 8. Đưa mã nguồn lên GitHub

Chỉ commit mã nguồn, tài nguyên đang dùng, giấy phép font, tài liệu và kiểm thử. `.gitignore` loại dữ liệu riêng, khóa/chứng chỉ, file build, log và artifacts; vẫn cần xem nội dung trước khi commit.

```powershell
git status --short
git add -A
git diff --cached --stat
git diff --cached
git commit -m "Update Telexi documentation"
git push
```

`git push` giả định nhánh đã có upstream. Với nhánh `main` chưa liên kết và remote `origin` đã cấu hình, dùng `git push -u origin main`.

Máy clone mới cần tự cấu hình bí mật; dữ liệu khách không đi cùng repository. Nếu bí mật từng được commit, xóa file hoặc thêm `.gitignore` không xóa nó khỏi lịch sử: cần thu hồi/đổi bí mật bị lộ và xử lý lịch sử phù hợp.
