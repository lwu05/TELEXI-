"""Read-only checks for a Telexi HTTPS deployment. Does not submit forms, send Telegram or generate load."""
import argparse
import re
import ssl
import sys
import urllib.error
import urllib.parse
import urllib.request


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('url', help='Root HTTPS URL, for example https://taxi.example.vn')
    args = parser.parse_args()
    parsed = urllib.parse.urlsplit(args.url)
    if (parsed.scheme != 'https' or not parsed.hostname or parsed.username or parsed.password
            or parsed.query or parsed.fragment or parsed.path not in ('', '/')):
        parser.error('Supply a root HTTPS URL without credentials, query parameters or fragments.')
    base = urllib.parse.urlunsplit(('https', parsed.netloc, '', '', ''))
    opener = urllib.request.build_opener(NoRedirect(),
        urllib.request.HTTPSHandler(context=ssl.create_default_context()))

    def get(url):
        req = urllib.request.Request(url, headers={'User-Agent': 'TelexiDeploymentCheck/1.0'})
        try:
            response = opener.open(req, timeout=15)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            body = response.read(1_000_001)
            if len(body) > 1_000_000:
                raise ValueError('Unexpected response size; check stopped.')
            return response.status, response.headers, body.decode('utf-8', errors='replace')

    failures = []

    def check(passed, name):
        print(('PASS ' if passed else 'FAIL ') + name, flush=True)
        if not passed:
            failures.append(name)

    try:
        status, headers, body = get(base + '/')
        check(status == 200, 'HTTPS homepage loads with certificate and hostname verification')
        check('booking-form' in body, 'Booking form is present')
        check(bool(headers.get('Strict-Transport-Security')), 'HSTS is enabled on the public hostname')
        check(headers.get('X-Content-Type-Options') == 'nosniff', 'MIME sniffing is disabled')
        csp = headers.get('Content-Security-Policy', '')
        check("script-src 'self'" in csp and "frame-ancestors 'none'" in csp,
              'CSP restricts browser scripts and framing')
        check('geolocation=(self)' in headers.get('Permissions-Policy', ''), 'Same-origin location access is allowed')
        check('name="__RequestVerificationToken"' in body, 'Booking form contains an antiforgery token')
        assets = set(re.findall(r'(?:src|href)="(/(?:css|js|images)/[^"\s]+|/favicon[^"\s]*)"', body))
        check(bool(assets), 'Local UI asset URLs are present')
        for asset in sorted(assets)[:12]:
            asset_status, _, _ = get(base + asset.replace('&amp;', '&'))
            check(asset_status == 200, 'Local asset ' + urllib.parse.urlsplit(asset).path)
        for path in ('/.git/config', '/appsettings.json', '/App_Data/bookings.jsonl.enc'):
            check(get(base + path)[0] in (403, 404), 'Private path is blocked: ' + path)
        status, private_headers, _ = get(base + '/admin/bookings')
        redirect = urllib.parse.urlsplit(urllib.parse.urljoin(base, private_headers.get('Location', '')))
        check(status in (302, 303) and redirect.netloc == parsed.netloc and redirect.path == '/admin/login',
              'Booking history redirects unauthenticated visitors to local admin login')
        status, login_headers, _ = get(base + '/admin/login')
        check(status == 200 and 'no-store' in login_headers.get('Cache-Control', ''), 'Admin login cannot be cached')
        status, redirect_headers, _ = get(urllib.parse.urlunsplit(('http', parsed.netloc, '/', '', '')))
        redirect = urllib.parse.urlsplit(urllib.parse.urljoin(base, redirect_headers.get('Location', '')))
        check(status in (301, 302, 307, 308) and redirect.scheme == 'https' and redirect.hostname == parsed.hostname,
              'HTTP redirects to HTTPS on the intended hostname')
    except (urllib.error.URLError, TimeoutError, ValueError, OSError):
        print('FAIL Connection/TLS/response check could not complete; no forms or notifications were sent.')
        return 2
    print('No login, booking, Telegram notification or load test was performed.')
    return 1 if failures else 0


if __name__ == '__main__':
    sys.exit(main())
