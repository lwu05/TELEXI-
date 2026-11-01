# Telexi repository context

- This is a small ASP.NET Core 10 MVC taxi booking site for Quảng Ngãi. Read `README.md` before changing deployment or personal data handling.
- Architecture reference: https://github.com/Sairyss/domain-driven-hexagon . Apply its separation of input DTOs, domain rules and infrastructure adapters pragmatically; avoid adding CQRS or layers without a concrete need.
- `BookingController` accepts only request DTOs. Validate business rules on the server. Do not trust client prices, distances, identifiers or timestamps.
- `EncryptedBookingStore` persists personal data using AES-GCM. Keep `Security:DataKey` outside source control. Do not expose plaintext booking records via public routes or logs.
- `TelegramNotifier` sends personal data to the configured operator chat. Any change to that flow must keep the privacy disclosure and failure handling accurate.
- Preserve antiforgery validation, request limits, rate limits, HTTPS and security headers. Do not add third party browser scripts or expose secret API keys in Razor/JavaScript.
- Run `dotnet build --no-restore` after code changes. Test form submission with an antiforgery cookie/token and verify errors do not reveal secrets.
