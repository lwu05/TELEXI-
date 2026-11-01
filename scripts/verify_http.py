"""Isolated local HTTP security/load checks. Requires an existing Debug build; no external APIs."""
import base64
import argparse
import concurrent.futures
import hashlib
import html
import http.cookies
import json
import os
from pathlib import Path
import re
import socket
import ssl
import subprocess
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

ROOT = Path(__file__).resolve().parents[1]


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def check(condition, message):
    if not condition:
        raise AssertionError(message)
    print("PASS " + message, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--production', action='store_true', help='Exercise Production startup and cookies with isolated local data.')
    options = parser.parse_args()
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    base = f"https://localhost:{port}"
    # Only the loopback server uses the local development certificate.
    opener = urllib.request.build_opener(NoRedirect(), urllib.request.HTTPSHandler(context=ssl._create_unverified_context()))
    with tempfile.TemporaryDirectory(prefix="telexi-http-audit-") as temporary:
        env = os.environ.copy()
        password = "Audit-" + os.urandom(16).hex()
        salt = os.urandom(16)
        hashed = hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 210000, 32)
        mode = "Production" if options.production else "Development"
        env.update({"ASPNETCORE_ENVIRONMENT": mode, "DOTNET_ENVIRONMENT": mode,
                    "Security__DataKey": base64.b64encode(os.urandom(32)).decode(),
                    "Admin__PasswordHash": base64.b64encode(salt).decode() + ":" + base64.b64encode(hashed).decode()})
        command = ["dotnet", str(ROOT / "bin/Debug/net10.0/Telexi.dll"), "--urls=" + base,
                   "--AllowedHosts=localhost",
                   "--Security:DataDirectory=" + str(Path(temporary) / "private"),
                   "--SiteSettings:TelegramBotToken=", "--SiteSettings:TelegramChatId=", "--SiteSettings:VietmapApiKey="]
        with open(Path(temporary) / "server.log", "wb") as log:
            process = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT,
                                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
            try:
                def send(path, payload=None, csrf=None, cookie="", form=False, extra=None):
                    headers = {"Cookie": cookie, **(extra or {})}
                    body = None
                    if payload is not None:
                        body = urllib.parse.urlencode(payload).encode() if form else json.dumps(payload).encode()
                        headers["Content-Type"] = "application/x-www-form-urlencoded" if form else "application/json"
                    if csrf:
                        headers["RequestVerificationToken"] = csrf
                    req = urllib.request.Request(base + path, body, headers)
                    try:
                        response = opener.open(req, timeout=10)
                    except urllib.error.HTTPError as error:
                        response = error
                    with response:
                        return response.status, response.headers, response.read().decode("utf-8", errors="replace")

                for _ in range(50):
                    if process.poll() is not None:
                        raise RuntimeError("Isolated server failed to start; no live data was used.")
                    try:
                        status, headers, body = send("/")
                        break
                    except urllib.error.URLError:
                        time.sleep(0.2)
                else:
                    raise RuntimeError("Isolated server startup timed out")
                check(status == 200, "Booking page loads")
                if options.production:
                    check(all('secure' in value.lower() for value in headers.get_all('Set-Cookie', [])),
                          "Production security gate passes and antiforgery cookies require HTTPS")
                cookies = http.cookies.SimpleCookie()
                for value in headers.get_all("Set-Cookie", []):
                    cookies.load(value)
                cookie = "; ".join(f"{key}={value.value}" for key, value in cookies.items())
                csrf = html.unescape(re.search(r'name="__RequestVerificationToken"[^>]*value="([^"]+)"', body)[1])
                check(headers.get("Content-Security-Policy") and headers.get("X-Frame-Options") == "DENY"
                      and "geolocation=(self)" in headers.get("Permissions-Policy", ""), "Security headers preserve same-origin location access")
                check("asp-append-version" not in body and re.search(r'/css/site.css\?v=', body), "CSS/JS use versioned URLs to avoid stale UI after updates")
                for asset in ["/css/site.css", "/css/fonts.css", "/js/site.js", "/js/map.js", "/js/booking-time.js",
                              "/images/ui-icons.svg", "/favicon.ico", "/site.webmanifest"]:
                    check(send(asset)[0] == 200, "Asset available: " + asset)
                for path in ["/App_Data/booking-statuses.json.enc", "/.git/config", "/appsettings.json"]:
                    check(send(path)[0] == 404, "Private file is not publicly served: " + path)
                sample = {"Code": "TX261029NOTFOUND", "Token": "a" * 43}
                # Use a valid 16-character code so the store, rather than model validation, rejects it.
                sample["Code"] = "TX261029NOTFOUND1"
                check(send("/Booking/Cancel", sample, cookie=cookie)[0] == 400, "Cancellation requires antiforgery cookie and token")
                check(send("/Booking/Create", {}, csrf, cookie)[0] == 400, "Booking form rejects invalid DTO with a valid antiforgery pair")
                check(send("/Booking/Cancel", sample, csrf, cookie)[0] == 404, "Unknown tracking token reveals no booking")
                check(send("/api/maps/search", {"Text": "Quảng Ngãi"}, cookie=cookie)[0] == 400, "Map proxy requires antiforgery validation")
                check(send("/api/maps/route", {"Pickup": {"Lat": 15, "Lng": 108}, "Dropoff": {"Lat": 16, "Lng": 109}}, csrf, cookie)[0] == 400,
                      "Unverified coordinates cannot be used for route estimates")
                oversized_status, _, oversized_body = send("/api/maps/route", {"Padding": "x" * 9000}, csrf, cookie)
                check(oversized_status in (400, 413) and "StackTrace" not in oversized_body,
                      f"Oversized map request is rejected safely (HTTP {oversized_status})")
                check(send("/admin/bookings")[0] == 302, "Booking history requires admin authentication")
                status, auth_headers, _ = send("/admin/login", {"Password": password, "__RequestVerificationToken": csrf}, cookie=cookie, form=True)
                check(status == 302, "Test admin signs in with antiforgery protection")
                for value in auth_headers.get_all("Set-Cookie", []):
                    cookies.load(value)
                admin_cookie = "; ".join(f"{key}={value.value}" for key, value in cookies.items())
                for path in ["/admin", "/admin/bookings"]:
                    status, private_headers, private_body = send(path, cookie=admin_cookie)
                    check(status == 200 and "no-store" in private_headers.get("Cache-Control", ""), "Admin response cannot be cached: " + path)
                status, _, escaped = send("/admin/bookings?q=" + urllib.parse.quote('<script>alert(1)</script>'), cookie=admin_cookie)
                check(status == 200 and '<script>alert(1)</script>' not in escaped, "Admin search output is HTML encoded")
                check(send("/admin/toggle", {"id": "00000000-0000-0000-0000-000000000001", "active": True}, cookie=admin_cookie, form=True)[0] == 400,
                      "Authenticated admin mutation still requires antiforgery validation")
                check(send('/admin/bookings/retry-notification', {'code': sample['Code'], 'acknowledgeDuplicate': True},
                           cookie=admin_cookie, form=True)[0] == 400, 'Retrying delivery requires an antiforgery token')
                status, retry_headers, retry_body = send('/admin/bookings', cookie=admin_cookie)
                retry_csrf = html.unescape(re.search(r'name="__RequestVerificationToken"[^>]*value="([^"]+)"', retry_body)[1])
                check(send('/admin/bookings/retry-notification', {'code': sample['Code'], 'acknowledgeDuplicate': False,
                           '__RequestVerificationToken': retry_csrf}, cookie=admin_cookie, form=True)[0] == 400,
                      'A manual resend requires explicit acknowledgement of possible duplicate delivery')

                def lookup(_):
                    start = time.perf_counter()
                    status, _, _ = send("/Booking/Status", sample, csrf, cookie)
                    return status, (time.perf_counter() - start) * 1000

                with concurrent.futures.ThreadPoolExecutor(max_workers=32) as pool:
                    results = list(pool.map(lookup, range(120)))
                check(all(status == 404 for status, _ in results), "120 status requests at concurrency 32 complete without 5xx or leaking data")
                timings = sorted(ms for _, ms in results)
                print(f"MEASURE http_status_requests=120 concurrency=32 p95_ms={timings[113]:.1f} max_ms={timings[-1]:.1f}", flush=True)
                limited = None
                for _ in range(100):
                    result = send("/Booking/Status", sample, csrf, cookie)
                    if result[0] == 429:
                        limited = result
                        break
                check(limited is not None and int(limited[1].get("Retry-After", "0")) > 0
                      and "no-store" in limited[1].get("Cache-Control", ""), "Burst requests receive a safe 429 response with Retry-After")
                check(not any(secret in limited[2] for secret in [password, env["Security__DataKey"], "StackTrace", "System.Exception"]),
                      "Error responses contain no configured secrets or stack traces")
                check(not (Path(temporary) / "private/bookings.jsonl.enc").exists(), "HTTP audit sent no real bookings or Telegram notifications")
            finally:
                process.terminate()
                process.wait(timeout=15)


if __name__ == "__main__":
    main()
