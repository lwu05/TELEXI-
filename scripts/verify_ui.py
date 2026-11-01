"""Render the local Razor page in an isolated Edge profile, without using live bookings or bot APIs."""
import base64
import html
import http.server
import json
import os
from pathlib import Path
import re
import socket
import subprocess
import tempfile
import threading
import time
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
EDGE = Path(os.environ.get("PROGRAMFILES(X86)", "C:/Program Files (x86)")) / "Microsoft/Edge/Application/msedge.exe"
OUTPUT = ROOT / "artifacts/ui-review"


def free_port():
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        return sock.getsockname()[1]


PROBE = r"""
window.addEventListener('load', async () => {
  await document.fonts.ready;
  const view = new URLSearchParams(location.search).get('view');
  if (view === 'scheduled') {
    const radio = document.querySelector('[name="timeOption"][value="scheduled"]');
    radio.checked = true; radio.dispatchEvent(new Event('change', { bubbles: true }));
    document.querySelector('.trip-extras').open = true;
    const roundtrip = document.querySelector('[name="IsRoundTrip"]');
    roundtrip.checked = true; roundtrip.dispatchEvent(new Event('change', { bubbles: true }));
    document.querySelector('#add-return-time').click();
  }
  const target = document.querySelector(view === 'hero' ? '.hero' : view === 'scheduled'
    ? '#pickup-time-wrap' : view === 'process' ? '#quy-trinh' : '#dat-xe');
  document.documentElement.style.scrollBehavior = 'auto';
  target.scrollIntoView({ block: 'start', behavior: 'instant' });
  const rect = selector => {
    const r = document.querySelector(selector).getBoundingClientRect();
    return { top: r.top, bottom: r.bottom, left: r.left, right: r.right, width: r.width, height: r.height };
  };
  const report = {
    width: innerWidth, view, overflow: document.documentElement.scrollWidth > innerWidth,
    form: rect('#booking-form'), side: rect('.booking-side'), process: rect('.booking-steps'),
    icons: [...document.querySelectorAll('.step-visual')].map(e => ({ y: e.getBoundingClientRect().top, width: e.getBoundingClientRect().width })),
    descriptionY: [...document.querySelectorAll('.steps article>p')].map(e => e.getBoundingClientRect().top),
    scheduleReady: !!window.telexiSchedule, mapReady: !!window.telexiMap,
    pickup: document.querySelector('#pickup-time').value,
    back: document.querySelector('#return-time').value,
    errors: window.auditErrors || [],
  };
  parent.postMessage(report, location.origin);
});
"""


def main():
    if not EDGE.exists():
        raise RuntimeError("Microsoft Edge is required for this local visual check")
    OUTPUT.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="telexi-ui-audit-") as temporary:
        port = free_port()
        env = os.environ.copy()
        for name in ["ASPNETCORE_HTTPS_PORT", "HTTPS_PORT"]:
            env.pop(name, None)
        env.update({"ASPNETCORE_ENVIRONMENT": "Development", "DOTNET_ENVIRONMENT": "Development",
                    "Security__DataKey": base64.b64encode(os.urandom(32)).decode()})
        command = ["dotnet", str(ROOT / "bin/Debug/net10.0/Telexi.dll"), f"--urls=http://127.0.0.1:{port}",
                   "--Security:DataDirectory=" + str(Path(temporary) / "private"),
                   "--SiteSettings:TelegramBotToken=", "--SiteSettings:TelegramChatId=", "--SiteSettings:VietmapApiKey="]
        with open(Path(temporary) / "server.log", "wb") as log:
            app = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT,
                                   creationflags=subprocess.CREATE_NO_WINDOW)
            mirror = None
            try:
                for _ in range(60):
                    try:
                        with urllib.request.urlopen(f"http://127.0.0.1:{port}/", timeout=2) as response:
                            page = response.read().decode("utf-8")
                        break
                    except OSError:
                        if app.poll() is not None:
                            raise RuntimeError("Isolated app failed to start")
                        time.sleep(.2)
                else:
                    raise RuntimeError("Isolated app startup timed out")
                page = page.replace("<head>", '<head><script src="/_observe.js"></script>')
                page = page.replace("</head>", '<script src="/_probe.js" defer></script></head>')

                class Handler(http.server.SimpleHTTPRequestHandler):
                    def __init__(self, *args, **kwargs):
                        super().__init__(*args, directory=str(ROOT / "wwwroot"), **kwargs)

                    def log_message(self, *_):
                        pass

                    def do_GET(self):
                        path = self.path.split("?", 1)[0]
                        content, content_type = None, "text/html; charset=utf-8"
                        if path == "/preview":
                            content = page
                        elif path == "/_probe.js":
                            content, content_type = PROBE, "text/javascript"
                        elif path == "/_observe.js":
                            content_type = "text/javascript"
                            content = "window.auditErrors=[];window.addEventListener('error',e=>auditErrors.push(e.message||e.target.src||'resource error'),true);"
                        elif path == "/":
                            from urllib.parse import parse_qs, urlsplit
                            query = parse_qs(urlsplit(self.path).query)
                            width, view = int(query["width"][0]), query["view"][0]
                            if width not in (360, 768, 1280) or view not in ("hero", "booking", "scheduled", "process"):
                                self.send_error(400)
                                return
                            content = f'''<!doctype html><html><head><style>body{{margin:0;background:#eef4f1}}iframe{{border:0;display:block;width:{width}px;height:1000px}}</style></head><body>
                                <iframe src="/preview?view={view}"></iframe><pre id="audit-report" hidden></pre>
                                <script>addEventListener('message',e=>{{if(e.origin===location.origin)document.getElementById('audit-report').textContent=JSON.stringify(e.data)}})</script></body></html>'''
                        if content is None:
                            return super().do_GET()
                        payload = content.encode("utf-8")
                        self.send_response(200)
                        self.send_header("Content-Type", content_type)
                        self.send_header("Content-Length", str(len(payload)))
                        self.end_headers()
                        self.wfile.write(payload)

                mirror = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
                threading.Thread(target=mirror.serve_forever, daemon=True).start()
                reports = []
                for width in [360, 768, 1280]:
                    for view in ["hero", "booking", "scheduled", "process"]:
                        capture = OUTPUT / f"{width}-{view}.png"
                        result = subprocess.run([str(EDGE), "--headless", "--disable-gpu", "--no-first-run",
                            "--no-default-browser-check", "--disable-background-networking", "--force-device-scale-factor=1",
                            "--user-data-dir=" + str(Path(temporary) / "edge"),
                            f"--window-size={max(500, width)},1000", "--virtual-time-budget=3000",
                            "--screenshot=" + str(capture), "--dump-dom",
                            f"http://127.0.0.1:{mirror.server_port}/?width={width}&view={view}"],
                            cwd=ROOT, capture_output=True, timeout=45, creationflags=subprocess.CREATE_NO_WINDOW)
                        output = result.stdout.decode("utf-8", errors="replace")
                        match = re.search(r'<pre id="audit-report" hidden="">(.*?)</pre>', output, re.S)
                        if not match:
                            raise RuntimeError(f"No browser result for {width}/{view}; exit={result.returncode}")
                        report = json.loads(html.unescape(match[1]))
                        assert report["width"] == width and not report["overflow"], report
                        assert not report["errors"] and report["scheduleReady"] and report["mapReady"], report
                        assert all(icon["width"] == 64 for icon in report["icons"]), report
                        if width > 1100:
                            assert abs(report["form"]["top"] - report["side"]["top"]) < 1, report
                            assert abs(report["form"]["bottom"] - report["side"]["bottom"]) < 1, report
                        if width > 760:
                            assert max(report["descriptionY"]) - min(report["descriptionY"]) < 1, report
                        else:
                            assert abs(report["descriptionY"][0] - report["descriptionY"][1]) < 1, report
                            assert abs(report["descriptionY"][2] - report["descriptionY"][3]) < 1, report
                        if view == "scheduled":
                            assert report["pickup"] and report["back"], report
                        reports.append(report)
                        print(f"PASS browser {width}px {view}: no overflow/errors; aligned cards and step icons", flush=True)
                (OUTPUT / "metrics.json").write_text(json.dumps(reports, indent=2), encoding="utf-8")
            finally:
                if mirror:
                    mirror.shutdown()
                    mirror.server_close()
                app.terminate()
                app.wait(timeout=15)


if __name__ == "__main__":
    main()
