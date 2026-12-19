"""Exercise a real Kestrel server with a disposable SQLite database. Python 3.9+."""

from argparse import ArgumentParser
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
    trace = {}
    with server(folder, 4) as call:
        start = time.monotonic()

        def observed(**data):
            return {"elapsedMs": round(1000 * (time.monotonic() - start)), **data}

        sample = {"name": "Ana Vale", "email": "ana@example.org", "source": "expo"}
        lead, headers = call("/leads", sample, key="form-01", expected=201)
        url = headers["Location"]
        check(url == "/leads/" + lead["id"], "Missing resource location")
        duplicate, headers = call("/leads", sample, key="form-01", expected=201)
        check(duplicate == lead and headers["Idempotency-Replayed"] == "true", "Bad replay")
        trace["create"] = observed(version=lead["version"], replayed=True)
        print("[1/5] POST duplicado retornou o mesmo lead e a mesma versao.")

        move = {"stage": "qualified", "expectedVersion": 1}
        updated, _ = call(url + "/stage", move, key="step-01")
        conflict, _ = call(url + "/stage", move, key="step-02", expected=409)
        check(conflict["title"] == "stale_version", "Wrong conflict reason")
        trace["advance"] = observed(version=updated["version"], conflict=conflict["title"])
        print("[2/5] Versao 2 gravada. A escrita concorrente desatualizada recebeu 409.")
        print("[3/5] Receptor indisponivel. Aguardando tentativas em 1, 2 e 4 segundos...")
        attempts = trace["attempts"] = []

        def observe_delivery():
            events = call("/events")[0]
            first = next(row for row in events if row["event"]["lead"]["version"] == 1)
            number = first["attempts"]
            if first["state"] in ("pending", "dead") and number > 0:
                if not attempts or attempts[-1]["number"] != number:
                    attempts.append(observed(number=number, state=first["state"],
                                             error=first["lastError"]))
            return first if first["state"] == "dead" else None

        dead = wait_for(observe_delivery, "No dead letter")
        check(dead["attempts"] == 4 and dead["lastError"] == "http_503", "Bad retry budget")
        event_id = dead["event"]["id"]
        pending = call("/events?state=pending")[0]
        check(len(pending) == 1 and pending[0]["attempts"] == 0, "Sequence violated")
        trace["blocked"] = observed(version=pending[0]["event"]["lead"]["version"],
                                     state=pending[0]["state"], attempts=pending[0]["attempts"])
        print("[4/5] Versao 1 em dead letter bloqueou a entrega da versao 2.")

    with server(folder, 0) as call:
        check(call(url)[0]["version"] == 2, "Restart lost the lead")
        trace["restart"] = observed()
        call(f"/events/{event_id}/replay", method="POST", expected=202)
        wait_for(lambda: len(call("/events?state=sent")[0]) == 2, "Replay failed")
        receipts = call("/mock/receipts")[0]
        check(len(receipts) == 2 and all(row["acceptedAt"] for row in receipts), "Missing receipt")
        check(receipts[1]["eventId"] == event_id and receipts[1]["calls"] == 5, "Wrong order")
        trace["delivered"] = observed(calls=[row["calls"] for row in reversed(receipts)])
        print("[5/5] API reiniciada. Replay entregou as duas versoes em ordem. OK")
    return trace


def record(trace):
    # Export only the allowlisted fields above, never URLs, IDs, headers or lead details.
    check([row["number"] for row in trace["attempts"]] == [1, 2, 3, 4],
          "A polling interval was missed. Run --record again to capture all attempts.")
    target = ROOT / "docs/trace.js"
    target.parent.mkdir(exist_ok=True)
    payload = json.dumps(trace, indent=2, ensure_ascii=True)
    target.write_text("// python scripts/demo.py --record\nconst trace = " + payload + ";\n",
                      encoding="utf-8")


if __name__ == "__main__":
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("--record", action="store_true", help="Save a sanitized trace for docs/")
    args = parser.parse_args()
    check(DLL.is_file(), "First run dotnet build in the repository root")
    with tempfile.TemporaryDirectory(prefix="leadrelay-") as scratch:
        trace = run(Path(scratch))
    if args.record:
        record(trace)
