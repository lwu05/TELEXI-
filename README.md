# Telexi

Ứng dụng ASP.NET Core 10 cho khách gửi yêu cầu đặt xe 4/7 chỗ tại Quảng Ngãi. Người vận hành xác nhận chuyến và giá qua điện thoại. Website không thu tiền. Khi đã điền bảng giá thật, website hiển thị khoảng giá tham khảo.

## Chạy tại máy phát triển

Yêu cầu .NET SDK 10. Tạo khóa AES 256 bit một lần và lưu vào .NET User Secrets:

```powershell
$keyBytes = New-Object byte[] 32
$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
try { $rng.GetBytes($keyBytes) } finally { $rng.Dispose() }
$dataKey = [Convert]::ToBase64String($keyBytes)
dotnet user-secrets set "Security:DataKey" $dataKey
dotnet user-secrets set "SiteSettings:TelegramBotToken" "BOT_TOKEN_CUA_BAN"
dotnet user-secrets set "SiteSettings:TelegramChatId" "CHAT_ID_CUA_BAN"
dotnet user-secrets set "SiteSettings:VietmapApiKey" "VIETMAP_KEY_CUA_BAN"
./scripts/SetAdminPassword.ps1
dotnet run --launch-profile https
```

**Cất giữ và sao lưu khóa riêng khỏi dữ liệu.** Mất khóa sẽ không thể giải mã các đơn đã lưu. Không tạo lại khóa sau mỗi lần chạy.

## Đưa mã nguồn lên GitHub

Chỉ commit mã nguồn, tài nguyên đang dùng, giấy phép font, tài liệu và kiểm thử. `.gitignore` loại file build, dữ liệu riêng, khóa/chứng chỉ, log, kết quả kiểm thử và bộ cài runtime. Bootstrap/jQuery cùng ba ảnh giao diện cũ không còn dùng đã được bỏ khỏi Git và gói publish; bản cục bộ có thể vẫn còn trong thư mục OneDrive.

```powershell
git add -A
git diff --cached --stat
git diff --cached -- appsettings.json appsettings.Development.json
git commit -m "Clean up Telexi source and unused assets"
git push -u origin main
```

Giữ bot token, khóa AES, VietMap API key và hash mật khẩu trong User Secrets/biến môi trường. Máy clone mới cần `dotnet restore` và cấu hình riêng theo hướng dẫn chạy phía trên; dữ liệu khách không đi theo repository. Xóa file khỏi commit mới không xóa bản đã có trong lịch sử Git.

## Triển khai

1. Cấu hình HTTPS và chứng chỉ TLS ở máy chủ hoặc reverse proxy. Nếu dùng reverse proxy, đặt `Security__KnownProxies` thành địa chỉ IP của proxy (nhiều địa chỉ ngăn bằng dấu `;`); ứng dụng chỉ nhận `X-Forwarded-For` và `X-Forwarded-Proto` từ các địa chỉ này, tối đa một bước chuyển tiếp. Không bật tin tất cả nguồn. Đặt `AllowedHosts` thành tên miền thật.
2. Cấp các biến môi trường `Security__DataKey`, `Admin__PasswordHash`, `SiteSettings__TelegramBotToken`, `SiteSettings__TelegramChatId`, `SiteSettings__VietmapApiKey`, và nên đặt `Security__DataDirectory` là thư mục bền vững **ngoài** thư mục web/publish, chỉ tài khoản chạy ứng dụng được đọc/ghi. Không đưa các giá trị này vào Git hoặc `appsettings.json`. Giới hạn key VietMap theo API/quota tại nhà cung cấp.
3. Dừng ứng dụng hoặc dùng snapshot ổ đĩa để sao lưu nhất quán **toàn bộ thư mục dữ liệu riêng**: `bookings.jsonl.enc`, `booking-statuses/`, snapshot `booking-statuses.json.enc` cũ nếu có, `drivers.json.enc`, `telegram-polling.enc` và `antiforgery-keys/`. Sao lưu khóa AES/chứng chỉ qua kênh bảo vệ riêng. Thử phục hồi định kỳ; không chạy binary cũ trên kho dữ liệu mới.
4. Chạy một instance duy nhất khi dùng kho file hiện tại. Nếu cần nhiều instance, chuyển `EncryptedBookingStore` sang cơ sở dữ liệu có giao dịch và hàng đợi thông báo.
5. Bot dùng `getUpdates` để nhận nút **Nhận cuốc**. Chỉ chạy một tiến trình đọc cập nhật cho cùng bot và gỡ webhook cũ nếu có; Telegram không cho dùng đồng thời webhook và `getUpdates`. Thông báo ban đầu đi qua hàng đợi bền vững, có trạng thái từng người nhận trong quản trị. Khi chưa rõ Telegram đã nhận tin hay chưa, khách được nhắc gọi hotline; quản trị kiểm tra trước khi chủ động gửi lại. Cần quy trình điều phối thủ công khi dịch vụ ngoài gián đoạn.
6. Trên Windows, khóa antiforgery được lưu trong `antiforgery-keys/` bên trong thư mục dữ liệu riêng và được Windows DPAPI bảo vệ. Trên Linux/macOS, cấu hình thêm `Security__CertificatePath` và `Security__CertificatePassword` cho tệp PFX có private key; sao lưu chứng chỉ theo cùng quy trình quản lý khóa. Không đặt chứng chỉ trong repo.
7. Production yêu cầu .NET và ASP.NET Core từ **10.0.14**, mật khẩu quản trị và `AllowedHosts` cụ thể. Cập nhật bản vá runtime trước khi triển khai. Không dùng thư mục OneDrive đang đồng bộ để lưu dữ liệu vận hành.

## Bảo mật và dữ liệu cá nhân

- Dữ liệu đơn được mã hóa bằng AES 256 GCM, mỗi bản ghi có nonce ngẫu nhiên và thẻ xác thực. Khóa được cung cấp từ User Secrets/biến môi trường, không nằm trong repo. File mã hóa ở `App_Data/bookings.jsonl.enc` nếu không đổi cấu hình.
- Form dùng antiforgery token, kiểm tra độ dài/định dạng ở server, giới hạn request 8 KB và giới hạn 5 lần gửi mỗi 10 phút theo IP. Các DTO chỉ cho phép những trường cần thiết, nên khách không thể tự đặt giá, mã đơn hay thời điểm tạo. Trang đặt xe và phản hồi hiển thị lưu ý bảo mật ngay trước nút gửi, không bắt khách đánh dấu checkbox.
- Giao diện không tải script từ CDN, không nhúng Vietmap API key vào trình duyệt, và có Content Security Policy cùng các HTTP security headers. Lỗi hệ thống không trả nội dung exception cho khách.
- Bản đồ tải ảnh nền OpenStreetMap khi khách bật bản đồ, chọn gợi ý hoặc dùng vị trí hiện tại. Trình duyệt gửi vùng xem bản đồ tới OpenStreetMap; máy chủ chuyển từ khóa địa chỉ/tọa độ tới VietMap để tìm vị trí và tuyến. Các endpoint VietMap chỉ nhận POST có antiforgery token, giới hạn 2 KB (riêng tính tuyến 8 KB) và 40 lần/phút/IP. Chỉ vị trí đã được máy chủ xác minh bằng chứng thực ngắn hạn mới được dùng để tính giá tham khảo; khách vẫn có thể nhập địa chỉ bằng tay và đặt xe khi dịch vụ bản đồ lỗi. Đọc trang `/Booking/Privacy` trước khi vận hành và hoàn tất chính sách lưu/xóa dữ liệu thực tế.
- Không ghi tên, địa chỉ, số điện thoại hoặc nội dung tin nhắn vào log. Mã đơn được ghi khi có lỗi lưu/gửi để điều tra.
- **Telegram vẫn nhận nội dung cá nhân ở dạng tin nhắn.** Đơn đặt xe được gửi cho chat chủ xe và nhóm tài xế phù hợp đang bật nhận đơn theo quy tắc 4/7 chỗ bên dưới; người được ghi nhận đầu tiên nhận tin riêng kèm số khách có thể chạm để gọi. Khi một tài xế nhận cuốc, bot gỡ nút nhận ở các tin nhắn đã gửi nếu Telegram cho phép; nút cũ còn lại vẫn trả lời rằng cuốc đã được nhận và không thể ghi đè người nhận. Tham chiếu chat/tin nhắn dùng để gỡ nút và lịch gửi sau được lưu mã hóa cùng trạng thái đơn. Trang khách đang mở tự cập nhật tên, số điện thoại đã đăng ký khi nhận cuốc, nhóm xe thực tế, loại xe và biển số; trạng thái chỉ đọc được bằng mã theo dõi ngẫu nhiên của đơn. Khách được nhắc gọi hotline để xác minh số lạ trước khi lên xe hoặc thanh toán. Lịch sử đơn chỉ có trên trang quản trị đã đăng nhập, đọc từ kho mã hóa và không được lưu vào bộ nhớ đệm HTTP. Lời nhắn liên hệ chỉ gửi cho chủ xe. Kết nối API dùng HTTPS, nhưng đây không phải mã hóa đầu cuối. Chỉ cấp quyền vào bot/chat cho người cần xử lý chuyến, bật xác thực mạnh cho các tài khoản Telegram và xóa tin nhắn theo thời hạn lưu giữ. Nếu cần bảo mật đầu cuối, thay Telegram bằng bảng điều hành có xác thực và phân quyền.
- Website không thể được bảo đảm “không còn lỗ hổng” chỉ bằng kiểm tra mã nguồn. Trước khi public cần kiểm tra cấu hình máy chủ/TLS, quyền file, dependency, sao lưu, thông báo lỗi, thử nghiệm thâm nhập và cập nhật bản vá thường xuyên.

Kiến trúc giữ đơn giản theo [Domain-Driven Hexagon](https://github.com/Sairyss/domain-driven-hexagon): `Booking` là bản ghi nghiệp vụ, DTO nhận dữ liệu HTTP, `EncryptedBookingStore` là adapter lưu trữ, `TelegramNotifier` là adapter gửi thông báo. Dự án nhỏ chưa cần CQRS hoặc nhiều tầng trừu tượng.

## Vận hành và kiểm thử

Xem [cập nhật runtime và hàng đợi ngày 30/10](docs/GO-LIVE-2026-10-30.md) và [báo cáo rà soát](docs/OPERATIONS-REVIEW-2026-10-29.md) để biết các thay đổi và giới hạn tải. Giới hạn đồng thời mỗi instance: 8 tác vụ ghi từ web, 16 bản đồ, 2 đăng nhập, 4 quản trị và 128 yêu cầu web công khai khác. Khi đầy, HTTP trả 429 kèm `Retry-After`; đây không phải cam kết số khách phục vụ.

Telegram giữ tối đa 8 tác vụ gửi/sửa và 128 chờ, ngân sách 20 lượt/giây; trả lời nút bấm có riêng 2 tác vụ, 16 chờ và 4 lượt/giây. Lưu mốc update đã xử lý trong file mã hóa để tiếp tục sau khởi động lại; mốc cũ hơn 6 ngày được bỏ vì Telegram có thể đổi dãy ID sau thời gian không hoạt động. `/start` và menu từ người lạ bị giới hạn riêng.

Bước mở cuốc cho xe 7 chỗ ghi người dự định gửi trước khi gọi API. Sau lỗi mạng, phản hồi không rõ hoặc dừng máy giữa chừng, không tự gửi lại cho người đó để tránh tin trùng. Hàng chờ nội bộ đầy hoặc phản hồi 429 ngắn, rõ ràng có thể thử lại. Quản trị cần kiểm tra log và mục Cần xử lý; cảnh báo chờ xe sau 5 phút vẫn hoạt động.

Với đơn mới, ý định gửi thông báo ban đầu được ghi trong **cùng bản ghi đơn mã hóa**, flush trước khi trả HTTP. Tác vụ nền xử lý tối đa hai đơn, mỗi đơn bốn người nhận đồng thời. Khi khởi động lại, hàng chờ phục hồi từ đơn đã ghi; đơn lịch sử không có cờ hàng đợi không bị gửi lại. Trạng thái tạo dở mà chưa có đơn được loại bỏ. Đuôi file ghi dở chưa kết thúc dòng được cách ly vào `.incomplete.enc`; bản ghi hoàn chỉnh bị hỏng vẫn dừng khởi động, cần phục hồi backup.

Kết quả gửi và ID tin nhắn lưu theo từng người nhận. Chỉ tự thử lại khi biết rõ chưa gửi, có backoff và giới hạn năm lần; lỗi không rõ hoặc restart trong lúc gửi hiện **Kiểm tra … thông báo Telegram** trong lịch sử quản trị. Kiểm tra với người nhận rồi xác nhận nguy cơ trùng để bấm gửi lại; các người đã gửi thành công không bị phát lại. Khách thấy hướng dẫn hotline nếu chưa chuyển được tới tài xế. Telegram không cung cấp khóa chống gửi trùng cho `sendMessage`, nên không xem việc đã lưu đơn là đảm bảo Telegram đã nhận tin. Các luồng giao lại, giới thiệu và cảnh báo không thuộc hàng đợi ban đầu này.

Các lệnh dưới đây dùng dữ liệu tạm và bot giả:

```powershell
dotnet build --no-restore
dotnet run --project tests/SecurityTests/SecurityTests.csproj --no-restore
dotnet run --project tests/PricingTests/PricingTests.csproj --no-restore
dotnet run --project tests/PerformanceTests/PerformanceTests.csproj --no-restore
node tests/browser-state.test.cjs
node tests/map-state.test.cjs
node tests/booking-time.test.cjs
python scripts/verify_http.py
python scripts/verify_http.py --production
python scripts/verify_ui.py
```

Kiểm tra HTTP mở server HTTPS localhost riêng, cần chứng chỉ development và quyền đọc khóa DPAPI; script tắt Telegram/VietMap thật. Không chạy kịch bản tải trên hệ thống đang có khách.

`--production` kiểm tra thêm khởi động Production trên runtime hiện tại và cookie bảo mật với dữ liệu tạm. Khi có domain thật, dùng `python scripts/verify_server.py https://TEN-MIEN-THAT` để kiểm tra đọc với TLS hợp lệ; không gửi đơn hoặc tạo tải. Cập nhật runtime Windows bằng `./scripts/UpdateRuntime.ps1` để tải/kiểm tra chữ ký và mã băm, sau đó thêm `-Install` để cài. Script không tự khởi động lại Windows.

Kiểm tra giao diện dùng Edge headless với hồ sơ tạm, HTML Razor từ server cô lập và tài nguyên trong project. Kết quả ở `artifacts/ui-review/` (không đưa vào Git/publish). Kiểm tra 360/768/1280px, icon/bố cục, hẹn giờ và lỗi tài nguyên/JavaScript; không gửi đơn thật.

Hẹn giờ dùng ngày, giờ và phút riêng, có chọn nhanh và luôn hiểu theo giờ Việt Nam (GMT+7), không phụ thuộc múi giờ máy khách. Có thể chọn giờ đón trong khoảng 5 phút tới 30 ngày. Giờ về không bắt buộc; nếu đã chọn, máy chủ kiểm tra sau giờ đón ít nhất 30 phút và không sớm hơn thời gian đến nơi theo tuyến do máy chủ tính được. Khi không lấy được tuyến, tài xế xác nhận quãng đường và giờ về qua điện thoại.

## Cấu hình giá

`pricing.config.json` là nguồn duy nhất cho bảng giá và phép tính cước. Mọi giá thật hiện là `null`, nên website ghi “Đang cập nhật” và “Liên hệ để báo giá”. Khi có giá thật, chỉnh hai loại xe trong `Pricing:Vehicles`, các bậc `Tiers`, biên độ `EstimateMarginPercent` và `FixedRoutes`; giữ đơn vị đồng, km. `UpToKm: null` là bậc cuối không giới hạn. Cập nhật `Pricing:Notice` trước khi công khai giá. Giá dùng số km tuyến đường do VietMap trả về trên server và các phụ phí đã cấu hình. Không còn tùy chọn thời gian chờ. Phí cầu đường, nếu phát sinh, được thống nhất với tài xế qua điện thoại và không nằm trong giá ước tính. Không đưa giá mẫu trong `tests/` lên bảng giá thật.

Tuyến VietMap thành công được lưu tạm trong bộ nhớ của từng instance tối đa 3 phút, với ngân sách cache xấp xỉ 8 MB; lỗi hoặc tuyến không có kết quả không được lưu. Giá vẫn được tính lại từ cấu hình hiện tại mỗi lần khách thay đổi tùy chọn chuyến đi.

```powershell
dotnet build --no-restore
dotnet run --project tests/PricingTests/PricingTests.csproj
```

Sau khi cấu hình giá thật, thử tuyến ngắn/dài, mốc bậc km, chuyến đêm và khứ hồi trước khi công bố. Dấu chống gửi trùng được lưu cùng đơn trong bản ghi mã hóa, được nạp trước khi mở HTTP và có hiệu lực 24 giờ. Gửi lại cùng ID/nội dung trả đúng mã đơn và mã theo dõi cũ, không gửi lại Telegram; nội dung khác bị từ chối. Áp dụng cho đơn mới có dấu này; đơn cũ vẫn đọc được. Mở lại form với ID mới được coi là yêu cầu mới. Kho vẫn chỉ cho một instance.

## Trang quản trị tài xế

Mở `/admin` sau khi chạy `./scripts/SetAdminPassword.ps1` trên máy phát triển và khởi động lại ứng dụng. Script hỏi mật khẩu tại terminal và lưu **hash PBKDF2** vào User Secrets; không lưu mật khẩu gốc trong repo. Để lấy hash cho máy chủ production, chạy script với `-PrintHash` rồi đặt giá trị đó vào biến môi trường `Admin__PasswordHash` trên máy chủ. Bảo vệ biến môi trường như bí mật. Trang quản trị dùng cookie đăng nhập, antiforgery token và giới hạn lần đăng nhập.

Để thêm tài xế: bảo tài xế mở bot Telegram Telexi và gửi `/start`; đăng nhập `/admin`, bấm **Tìm chat gần đây**, chọn đúng người, điền số điện thoại, chọn nhóm xe **4 chỗ / 7 chỗ**, loại xe, biển số rồi bấm **Thêm**. Có thể nhập chat ID thủ công nếu không thấy trong danh sách. Bấm **Gửi thử** để xác nhận bot có thể liên hệ, rồi để trạng thái **Đang nhận đơn**. Có thể **Tạm dừng** bất cứ lúc nào. Bấm **Sửa thông tin tài xế và xe** để cập nhật hồ sơ cũ; hồ sơ thiếu thông tin xe hoặc không thuộc nhóm 4/7 chỗ cần được cập nhật trước khi nhận cuốc. Chỉ thêm người được phép xử lý dữ liệu khách. Danh sách gồm cả số điện thoại và biển số được mã hóa AES-GCM tại `App_Data/drivers.json.enc`, chỉ hiện trên trang quản trị và không gửi kèm tin nhắn Telegram cho khách. Nếu bot đang dùng webhook hoặc có tiến trình khác đọc cập nhật, cả tìm chat và nút nhận cuốc sẽ không hoạt động trong instance này.

Cuốc **4 chỗ** gửi trước cho tài xế đăng ký xe 4 chỗ đủ hồ sơ đang bật. Trong 30 giây đầu, máy chủ chỉ cho nhóm này nhận. Nếu chưa ai nhận, tác vụ nền mở và gửi cho xe 7 chỗ; xe 4 chỗ vẫn được nhận, người đầu tiên được máy chủ ghi nhận thắng. Tác vụ kiểm tra mỗi 5 giây nên thời điểm gửi thường khoảng 30–35 giây, tùy mạng. Không có xe 4 chỗ phù hợp thì gửi xe 7 chỗ ngay; nếu toàn bộ lần gửi đầu tới xe 4 chỗ thất bại thì mở nhóm 7 chỗ ở lần kiểm tra kế tiếp. Cuốc **7 chỗ** chỉ gửi cho xe 7 chỗ; xe 4 chỗ bị chặn ở máy chủ, kể cả dùng nút cũ. Chủ xe luôn nhận thông báo ngay; nếu chat chủ xe cũng là tài xế 7 chỗ đang chờ mở cuốc 4 chỗ, bot thêm nút vào tin đã gửi thay vì gửi lại toàn bộ đơn. Lịch gửi sau và các tài xế đã gửi thành công được lưu mã hóa để tiếp tục sau khi khởi động lại; lỗi mạng giữa gửi và lưu vẫn có thể cần kiểm tra thủ công. Giao lại cuốc áp dụng cùng quy tắc và loại người từng trả cuốc. Website giữ loại xe khách đã đặt để tính giá tham khảo, đồng thời hiện nhóm xe thực tế của người nhận; giá cuối cùng vẫn phải được khách xác nhận trước chuyến.

Nút **Nhận cuốc** chỉ xuất hiện cho tài xế đang bật nhận đơn, dùng chat riêng với bot và có đủ số chỗ cùng thông tin xe. Bot đối chiếu người bấm với chat ID đã đăng ký; cuốc đầu tiên được lưu, các lượt bấm sau nhận thông báo đã có tài xế. Cuốc đi ngay chưa được nhận hết hiệu lực sau 24 giờ kể từ lúc đặt/giao lại. Cuốc hẹn giờ giữ hiệu lực tới 24 giờ sau mốc muộn hơn giữa giờ đón và lúc giao lại; không hết hạn chỉ vì đã đặt trước nhiều ngày. Sau khi khởi động lại ứng dụng, bảo tài xế gửi lại `/start` nếu danh sách **Tìm chat gần đây** trống. Để kiểm tra luồng nhận cuốc từ đầu đến cuối, cần bot token thật, ít nhất một tài xế đã bật và không có webhook hoặc tiến trình khác đang đọc cùng bot.

Sau khi nhận cuốc, tài xế bấm **Đã gọi khách** sau khi thực sự gọi để xác nhận chuyến và giá. Đây là xác nhận do tài xế tự báo, không phải bằng chứng cuộc gọi. Nếu không thể đón, bấm **Không thể đón** để trả cuốc; bot báo chủ xe và giao lại cho các tài xế phù hợp khác, trừ người vừa trả cuốc. Mỗi lần giao cuốc chỉ một tài xế được ghi nhận. Nếu sau 5 phút chưa có tài xế nhận hoặc người nhận chưa báo gọi khách, bot gửi cảnh báo vào chat chủ xe; quản trị viên cần gọi khách và sắp xếp xe thủ công. Hệ thống không tự thực hiện cuộc gọi điện thoại. Khách đang mở trang sẽ thấy trạng thái giao lại và hướng dẫn gọi hotline nếu chờ quá 5 phút. Trạng thái và các lần trả cuốc được lưu trong kho mã hóa; nếu bot lỗi gửi cảnh báo, tác vụ sẽ thử lại. Chỉ chạy một instance ứng dụng với kho file hiện tại.

## Menu và tiến độ chuyến

Tài xế gửi **/start** hoặc **/menu** trong chat riêng với bot để mở các nút **Sẵn sàng / Đang bận**, **Cuốc đang nhận**, **Giới thiệu tài xế 7 chỗ**. Chọn Đang bận sẽ ngừng nhận thông báo mới và chặn nhận qua nút cũ. Chọn Sẵn sàng không ghi đè việc quản trị tạm dừng tài xế. Một cuốc mới đi ngay đang nhận sẽ giữ tài xế cho tới khi hoàn tất hoặc trả cuốc; với cuốc hẹn giờ, việc giữ tài xế bắt đầu trước giờ đón 30 phút hoặc khi báo đã đón. Tài xế vẫn cần kiểm tra lịch hẹn, quãng đường và thời gian thực tế trước khi xác nhận; ứng dụng chưa tự giải bài toán xếp lịch nhiều chuyến tương lai. Đơn lịch sử được tạo trước khi có chức năng tiến độ không tự giữ tài xế hoặc tự được coi là đã hoàn tất.

Trong tin xác nhận nhận cuốc, tài xế chọn **Đến sau 5/10/15 phút**, **Đã đón khách**, rồi **Hoàn tất cả chuyến**. Khách đang mở trang thấy giờ đến dự kiến, đã đón và hoàn tất; đây là mốc do tài xế tự báo, không phải dữ liệu GPS hay bằng chứng cuộc gọi. Chỉ người đang được ghi nhận nhận cuốc mới cập nhật được; không thể hoàn tất trước khi báo đã đón, hoặc trả cuốc sau khi đã đón. Với khứ hồi, chỉ báo Hoàn tất sau cả lượt đi và lượt về. Hoàn tất gỡ việc giữ tài xế tự động, nhưng giữ nguyên lựa chọn Đang bận nếu tài xế đã tự bật. Dùng Cuốc đang nhận để mở lại các nút nếu mất tin nhắn ban đầu.

## Giới thiệu tài xế và hủy yêu cầu

Tài xế đã được quản trị đăng ký và đang được bật có thể chọn mã cuốc 7 chỗ đang chờ trong menu giới thiệu, rồi chọn tài xế 7 chỗ đã đăng ký, sẵn sàng và không có cuốc cần phục vụ. Menu cho người giới thiệu chỉ hiển thị mã cuốc, không lộ số khách hoặc địa chỉ. Bot gửi lời mời riêng tới người được chọn; họ phải tự bấm nhận bằng tài khoản Telegram đã đăng ký. Giới thiệu không giữ cuốc và không cho xe 4 chỗ nhận thay. Người phù hợp nhận trước vẫn thắng. Nếu người được mời nhận bằng nút nhận thông thường, hệ thống vẫn ghi nhận lời giới thiệu đã gửi trong lượt giao cuốc đó. Tên và ID người giới thiệu, người được mời, mốc mời và mốc nhận được lưu mã hóa; khách chỉ thấy người thực sự nhận cùng thông tin xe. Người chưa đăng ký phải liên hệ chủ xe để xác minh và được thêm hồ sơ; bot không tự cấp quyền hoặc gửi dữ liệu khách cho người lạ. Bấm lặp lời giới thiệu đã gửi không gửi thêm lời mời; nếu gửi thất bại, có thể bấm lại. Lỗi mạng hoặc dừng máy giữa gửi và lưu vẫn cần quản trị kiểm tra.

Khách có thể bấm **Hủy yêu cầu** trên trang xác nhận khi chưa có tài xế nhận, bằng mã theo dõi riêng và antiforgery token. Hủy và nhận cuốc dùng cùng khóa ghi: nếu tài xế đã nhận trước, khách được yêu cầu liên hệ tài xế/hotline; nếu hủy trước, mọi nút nhận cũ bị chặn, lịch gửi sau và nhắc điều phối dừng lại. Hủy vẫn giữ lịch sử mã hóa, không phải thao tác xóa dữ liệu. Bot gỡ nút nhận và báo chủ xe; nếu Telegram lỗi, trạng thái hủy trên máy chủ vẫn có hiệu lực và được ghi cảnh báo để kiểm tra. Bấm hủy lặp không tạo thêm thông báo.

Trang lịch sử quản trị có lọc **Cần xử lý**, chưa có tài xế, chưa báo gọi, giao lại, đang chở khách, hoàn tất và đã hủy. Cần xử lý bao gồm cuốc đi ngay còn hiệu lực và các cuốc hẹn giờ chưa được xử lý, kể cả đặt từ nhiều ngày trước. Tìm kiếm bao gồm người giới thiệu và tài xế từng trả cuốc. Phần **Thống kê theo tài xế** đếm toàn bộ lần nhận, trả cuốc, hoàn tất, đề cử và đề cử đã được nhận; các mốc hoàn tất do tài xế tự báo. Tổng km dự kiến của trang là km trong các yêu cầu có dữ liệu, bao gồm yêu cầu đã hủy, không phải km thực tế đã chạy.

Sau khi nhận cuốc thành công, bot gửi riêng cho tài xế mã đơn và số khách để chạm gọi xác nhận chuyến và giá. Đăng nhập `/admin/bookings` hoặc bấm **Xem lịch sử đơn hàng** trong `/admin` để xem bảng 20 đơn mỗi trang: thông tin khách, tuyến đường, loại chuyến, km dự kiến và tài xế đã nhận (kèm số điện thoại hiện tại của tài xế nếu có). Có thể tìm trên toàn bộ lịch sử theo mã đơn, khách, số điện thoại, địa chỉ, tài xế, xe, biển số, loại chuyến và trạng thái; chọn thứ tự mới nhất hoặc cũ nhất trước. Các ô thống kê tính trên toàn bộ đơn đã lưu; tổng km cộng cả hai chiều cho đơn khứ hồi có đủ dữ liệu tuyến. Đơn cũ hoặc đơn không lấy được tuyến chiều về hiện “Chưa đủ dữ liệu” và không được cộng vào tổng km. Trạng thái **Đã nhận** chỉ có nghĩa tài xế đã bấm nhận cuốc, không xác nhận đã gọi khách hay hoàn tất chuyến. Trang này chứa dữ liệu cá nhân nên chỉ cấp tài khoản quản trị cho người vận hành được phép xem; xóa dữ liệu theo chính sách lưu giữ thực tế.

Nếu khách chọn **Khứ hồi**, form cho nhập giờ về dự kiến nhưng không bắt buộc. Lượt về được hiểu là đi từ điểm đến trở lại điểm đón ban đầu; Telegram và lịch sử đơn hiển thị rõ chiều về và giờ đã chọn, hoặc ghi chưa chọn để tài xế gọi xác nhận. Máy chủ hỏi VietMap riêng cho chiều đi và chiều về, rồi hiển thị tổng km là tổng hai tuyến; thời gian hiển thị cạnh bản đồ vẫn là thời gian lượt đi. Nếu thiếu tuyến chiều về, không tự nhân đôi km lượt đi và không hiện giá tham khảo. Khi bảng giá được cấu hình, giá tham khảo vẫn dùng phụ phí khứ hồi trong `Pricing:Vehicles:*:RoundTripPercent` trên giá lượt đi; giờ về, tuyến thực tế và giá cuối cùng vẫn phải xác nhận qua điện thoại. Không tự coi một cuốc khứ hồi là đã hoàn tất sau khi tài xế bấm nhận.
