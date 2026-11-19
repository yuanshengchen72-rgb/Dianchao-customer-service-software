"""Local smoke/load test against the Release build. All shops and keys are synthetic."""
import concurrent.futures
import contextlib
import hashlib
import hmac
import json
import math
import os
from pathlib import Path
import secrets
import socket
import sqlite3
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request


def run():
    executable = Path(__file__).parent / "bin/Release/net10.0/PushPilot.exe"
    if not executable.is_file():
        raise SystemExit("Build PushPilot.csproj in Release first.")
    with tempfile.TemporaryDirectory() as directory:
        db_path = Path(directory) / "inbox.sqlite"
        with socket.socket() as reserve:
            reserve.bind(("127.0.0.1", 0))
            port = reserve.getsockname()[1]
        url = f"http://127.0.0.1:{port}/doudian/push"
        key = "load-test"
        secret = secrets.token_hex(32)
        env = {**os.environ, "DOUDIAN_APP_KEY": key, "DOUDIAN_APP_SECRET": secret,
               "DOUDIAN_INBOX_PATH": str(db_path)}
        handshake = [{"tag": "0", "msg_id": "0", "data": "test"}]

        def post(events, wrong_signature=False):
            body = json.dumps(events, ensure_ascii=False, separators=(",", ":")).encode()
            signature = hmac.new(secret.encode(), key.encode() + body + secret.encode(),
                                 hashlib.sha256).hexdigest()
            req = urllib.request.Request(url, data=body, headers={
                "app-id": key, "event-sign": "0" * 64 if wrong_signature else signature,
                "Content-Type": "application/json"})
            try:
                with urllib.request.urlopen(req, timeout=5) as response:
                    assert json.load(response) == {"code": 0, "msg": "success"}
                    return response.status
            except urllib.error.HTTPError as failure:
                with failure:
                    return failure.code

        @contextlib.contextmanager
        def running():
            proc = subprocess.Popen([str(executable), f"--PushPort={port}"], env=env,
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            try:
                for _ in range(100):
                    if proc.poll() is not None:
                        raise RuntimeError("Receiver exited before readiness.")
                    try:
                        if post(handshake) == 200:
                            break
                    except urllib.error.URLError:
                        pass
                    time.sleep(.1)
                else:
                    raise RuntimeError("Receiver failed readiness.")
                yield proc
            finally:
                if proc.poll() is None:
                    proc.terminate()
                proc.wait(timeout=10)

        def batch(shop):
            rows = []
            for i in range(10):
                data = {"shop_id": str(shop), "text": f"模拟消息 {i}"}
                rows.append({"tag": "local-fixture", "msg_id": f"{shop}-{i}",
                             "data": data if i % 2 else json.dumps(data, ensure_ascii=False)})
            return rows

        def deliver(shop):
            start = time.perf_counter()
            assert post(batch(shop)) == 200
            return (time.perf_counter() - start) * 1000

        def counts():
            with contextlib.closing(sqlite3.connect(db_path)) as db:
                return db.execute("SELECT count(*), count(DISTINCT shop_id) FROM inbox").fetchone()

        memory_samples = []
        with running() as proc:
            assert post(handshake, wrong_signature=True) == 401
            assert post([batch(999)[0], {"tag": "invalid"}]) == 400
            assert counts() == (0, 0)
            stop = threading.Event()
            def sample_memory():
                try:
                    import psutil
                except ImportError:
                    return
                receiver = psutil.Process(proc.pid)
                while not stop.is_set():
                    memory_samples.append(receiver.memory_info().private / (1024 * 1024))
                    stop.wait(.02)

            sampler = threading.Thread(target=sample_memory)
            sampler.start()
            try:
                start = time.perf_counter()
                with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
                    latencies = list(pool.map(deliver, range(300)))
                elapsed = time.perf_counter() - start
                assert counts() == (3000, 300)
                with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
                    list(pool.map(deliver, range(300)))
                assert counts() == (3000, 300)
            finally:
                stop.set()
                sampler.join()
        with running():
            assert post(batch(0)) == 200
            assert counts() == (3000, 300)
        p95 = sorted(latencies)[math.ceil(len(latencies) * .95) - 1]
        print(f"300 synthetic shops, 3000 unique events, 8 concurrent clients; elapsed={elapsed:.2f}s, "
              f"p95 HTTP acknowledgement for 10 events={p95:.1f}ms")
        if memory_samples:
            print(f"Sampled peak receiver private commit={max(memory_samples):.1f} MiB")
        print("PASS signature rejection, atomic invalid-batch rejection, replay deduplication, restart")


if __name__ == "__main__":
    run()
