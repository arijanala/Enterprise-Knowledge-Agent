"""Tiny sample service for the optional local kind demo.

Serves liveness (/healthz), readiness (/readyz) and status (/status). The status endpoint
exposes the service version, the pod (replica) hostname and a deterministic simulated state.
The state is changed only by the demo operator through scripts/k8s-demo.ps1; the agent's
Kubernetes service account cannot change it.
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
SIMULATED_STATE = os.environ.get("SIMULATED_STATE", "healthy").strip().lower()
if SIMULATED_STATE not in ("healthy", "degraded", "unavailable"):
    SIMULATED_STATE = "healthy"
SIMULATED_DEGRADATION = os.environ.get(
    "SIMULATED_DEGRADATION",
    "elevated request latency during a simulated traffic burst (demo only)",
)
STARTED_AT = datetime.now(timezone.utc)


def identity():
    return {
        "service": SERVICE_NAME,
        "version": APP_VERSION,
        "replica": socket.gethostname(),
    }


def observed_at():
    return datetime.now(timezone.utc).isoformat().replace("+00:00", "Z")


def status_payload():
    uptime = int((datetime.now(timezone.utc) - STARTED_AT).total_seconds())
    if SIMULATED_STATE == "degraded":
        status = "degraded"
        summary = SIMULATED_DEGRADATION
    elif SIMULATED_STATE == "unavailable":
        status = "unavailable"
        summary = "Simulated service outage; readiness is failing (demo only)."
    else:
        status = "healthy"
        summary = "Sample service is healthy; readiness and health probes pass."
    return {
        "status": status,
        "summary": summary,
        "simulatedState": SIMULATED_STATE,
        "observedAt": observed_at(),
        "uptimeSeconds": uptime,
        **identity(),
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
            # Liveness stays successful unless the process itself is gone.
            self._send(200, {"status": "ok", **identity()})
        elif path == "/readyz":
            ready = SIMULATED_STATE != "unavailable"
            self._send(200 if ready else 503, {"ready": ready, **identity()})
        elif path == "/status":
            payload = status_payload()
            self._send(503 if SIMULATED_STATE == "unavailable" else 200, payload)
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
        f"{SERVICE_NAME} {APP_VERSION} serving on :{PORT} as {socket.gethostname()} "
        f"(simulated state: {SIMULATED_STATE})",
        flush=True,
    )
    try:
        server.serve_forever()
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
