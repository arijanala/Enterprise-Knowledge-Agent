"""Tiny sample service for the optional local kind demo.

Serves a readiness/health probe plus a status endpoint that exposes the service
version and the pod (replica) hostname. No third-party packages are required.
"""

import json
import os
import signal
import socket
import threading
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

SERVICE_NAME = os.environ.get("SERVICE_NAME", "payments-api")
APP_VERSION = os.environ.get("APP_VERSION", "1.0.0")
PORT = int(os.environ.get("PORT", "8080"))
SIMULATED_DEGRADATION = os.environ.get(
    "SIMULATED_DEGRADATION",
    "elevated request latency during a simulated traffic burst",
)
STARTED_AT = datetime.now(timezone.utc)


def identity():
    return {
        "service": SERVICE_NAME,
        "version": APP_VERSION,
        "replica": socket.gethostname(),
    }


class Handler(BaseHTTPRequestHandler):
    server_version = "knowledge-agent-sample/" + APP_VERSION

    def _send(self, status, payload):
        body = json.dumps(payload, sort_keys=True).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        path = self.path.split("?", 1)[0].rstrip("/") or "/"
        if path == "/healthz":
            self._send(200, {"status": "ok", **identity()})
        elif path == "/readyz":
            self._send(200, {"ready": True, **identity()})
        elif path == "/status":
            uptime = int((datetime.now(timezone.utc) - STARTED_AT).total_seconds())
            self._send(
                200,
                {
                    "status": "ok",
                    "simulatedDegradation": SIMULATED_DEGRADATION,
                    "uptimeSeconds": uptime,
                    **identity(),
                },
            )
        elif path == "/":
            self._send(
                200,
                {
                    "message": "sample service for the KnowledgeAgent kind demo",
                    **identity(),
                },
            )
        else:
            self._send(404, {"error": "not found", **identity()})

    def log_message(self, fmt, *args):
        print("%s %s" % (self.address_string(), fmt % args), flush=True)


def main():
    server = ThreadingHTTPServer(("0.0.0.0", PORT), Handler)

    def stop(signum, frame):
        threading.Thread(target=server.shutdown, daemon=True).start()

    signal.signal(signal.SIGTERM, stop)
    signal.signal(signal.SIGINT, stop)
    print(
        f"{SERVICE_NAME} {APP_VERSION} serving on :{PORT} as {socket.gethostname()}",
        flush=True,
    )
    try:
        server.serve_forever()
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
