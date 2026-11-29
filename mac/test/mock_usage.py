# Fake /api/oauth/usage for CI: the first request gets 429 with Retry-After, later ones get usage data.
# Logs one line per request (time and status) to the file given as argv[2]. Never logs headers.
import json
import sys
import time
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer

RETRY_AFTER = int(sys.argv[1])
LOG = sys.argv[2]
count = 0


class Handler(BaseHTTPRequestHandler):
    def do_GET(self):
        global count
        count += 1
        if count == 1:
            status, body, extra = 429, {"error": {"type": "rate_limit_error", "message": "Rate limited."}}, {"Retry-After": str(RETRY_AFTER)}
        else:
            now = datetime.now(timezone.utc)
            body = {
                "five_hour": {"utilization": 42.0, "resets_at": (now + timedelta(hours=3, minutes=7)).isoformat()},
                "seven_day": {"utilization": 17.0, "resets_at": (now + timedelta(days=2, hours=5)).isoformat()},
            }
            status, extra = 200, {}
        data = json.dumps(body).encode()
        self.send_response(status)
        for k, v in extra.items():
            self.send_header(k, v)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)
        with open(LOG, "a") as f:
            f.write(f"{time.time():.1f} {status}\n")

    def log_message(self, *args):
        pass


HTTPServer(("127.0.0.1", 8765), Handler).serve_forever()
