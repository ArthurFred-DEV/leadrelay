"""Exercise a real Kestrel server with a disposable SQLite database. Python 3.9+."""

from contextlib import contextmanager
from pathlib import Path
import json
import os
import socket
import subprocess
import tempfile
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "src/LeadRelay/bin/Debug/net8.0/LeadRelay.dll"
HTTP = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def check(condition, message):
    if not condition:
        raise RuntimeError(message)


def wait_for(probe, reason, timeout=25):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := probe():
            return result
        time.sleep(0.15)
    raise TimeoutError(reason)


def request_to(port):
    def request(path, payload=None, *, key=None, expected=200, method=None):
        headers = {"Content-Type": "application/json"}
        if key:
            headers["Idempotency-Key"] = key
        body = None if payload is None else json.dumps(payload).encode()
        req = urllib.request.Request(
            f"http://127.0.0.1:{port}{path}", data=body, headers=headers, method=method
        )
        try:
            response = HTTP.open(req, timeout=7)
        except urllib.error.HTTPError as error:
            response = error
        with response:
            data = response.read()
            check(response.status == expected, f"{path}: {response.status} {data!r}")
            return json.loads(data) if data else None, response.headers

    return request


@contextmanager
def server(folder, failures):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    request = request_to(port)
    receiver = f"http://127.0.0.1:{port}/mock/events"
    command = [
        "dotnet", str(DLL), f"--Relay:Port={port}",
        f"--Relay:Database={folder / 'demo.db'}", f"--Relay:Receiver={receiver}",
        f"--Relay:MockFailures={failures}", "--Logging:LogLevel:Default=Warning",
    ]
    process = subprocess.Popen(
        command, cwd=folder,
        creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
    )
    try:
        def ready():
            check(process.poll() is None, "Kestrel stopped during startup")
            try:
                return request("/health")[0].get("status") == "ok"
            except urllib.error.URLError:
                return False

        wait_for(ready, "API did not become healthy")
        yield request
    finally:
        if process.poll() is None:
            process.terminate()
            try:
                process.wait(timeout=6)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()


def run(folder):
    with server(folder, 4) as call:
        sample = {"name": "Ana Vale", "email": "ana@example.org", "source": "expo"}
        lead, headers = call("/leads", sample, key="form-01", expected=201)
        url = headers["Location"]
        check(url == "/leads/" + lead["id"], "Missing resource location")
        duplicate, headers = call("/leads", sample, key="form-01", expected=201)
        check(duplicate == lead and headers["Idempotency-Replayed"] == "true", "Bad replay")
        print("[1/5] POST duplicado retornou o mesmo lead e a mesma versao.")

        move = {"stage": "qualified", "expectedVersion": 1}
        call(url + "/stage", move, key="step-01")
        conflict, _ = call(url + "/stage", move, key="step-02", expected=409)
        check(conflict["title"] == "stale_version", "Wrong conflict reason")
        print("[2/5] Versao 2 gravada. A escrita concorrente desatualizada recebeu 409.")
        print("[3/5] Receptor indisponivel. Aguardando tentativas em 1, 2 e 4 segundos...")
        dead = wait_for(lambda: call("/events?state=dead")[0], "No dead letter")[0]
        check(dead["attempts"] == 4 and dead["lastError"] == "http_503", "Bad retry budget")
        event_id = dead["event"]["id"]
        pending = call("/events?state=pending")[0]
        check(len(pending) == 1 and pending[0]["attempts"] == 0, "Sequence violated")
        print("[4/5] Versao 1 em dead letter bloqueou a entrega da versao 2.")

    with server(folder, 0) as call:
        check(call(url)[0]["version"] == 2, "Restart lost the lead")
        call(f"/events/{event_id}/replay", method="POST", expected=202)
        wait_for(lambda: len(call("/events?state=sent")[0]) == 2, "Replay failed")
        receipts = call("/mock/receipts")[0]
        check(len(receipts) == 2 and all(row["acceptedAt"] for row in receipts), "Missing receipt")
        check(receipts[1]["eventId"] == event_id and receipts[1]["calls"] == 5, "Wrong order")
        print("[5/5] API reiniciada. Replay entregou as duas versoes em ordem. OK")


if __name__ == "__main__":
    check(DLL.is_file(), "First run dotnet build in the repository root")
    with tempfile.TemporaryDirectory(prefix="leadrelay-") as scratch:
        run(Path(scratch))
