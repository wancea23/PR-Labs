import http.client
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def find_dll(name):
    candidates = [
        os.path.join(os.environ.get("USERPROFILE", os.path.expanduser("~")), "prlab1-data", "build", "bin", name, "release", f"{name}.dll"),
        os.path.join(ROOT, name, "bin", "Release", "net8.0", f"{name}.dll"),
    ]
    for path in candidates:
        if os.path.exists(path):
            return path
    return candidates[0]


BROKER_DLL = find_dll("HttpBroker")
PUB_DLL = find_dll("HttpPublisher")
SUB_DLL = find_dll("HttpSubscriber")
TOKENS_FILE = os.path.join(ROOT, "tokens.txt")


def request(port, method, path, body=None, headers=None):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=5)
    hdrs = dict(headers or {})
    if body is not None and not isinstance(body, (bytes, bytearray)):
        body = json.dumps(body).encode("utf-8")
        hdrs.setdefault("Content-Type", "application/json")
    conn.request(method, path, body=body, headers=hdrs)
    resp = conn.getresponse()
    raw = resp.read().decode("utf-8", errors="replace")
    out_headers = dict(resp.getheaders())
    status = resp.status
    conn.close()
    return status, out_headers, raw


def wait_port(port):
    deadline = time.time() + 10
    while time.time() < deadline:
        try:
            status, _, _ = request(port, "GET", "/topics")
            if status == 200:
                return
        except Exception:
            time.sleep(0.1)
    raise RuntimeError(f"HttpBroker did not start on port {port}")


def drain(pipe):
    for _ in pipe:
        pass


def start_broker(port, data_dir, tokens=None):
    cmd = ["dotnet", BROKER_DLL, str(port), "--data", data_dir]
    if tokens:
        cmd += ["--tokens", tokens]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    threading.Thread(target=drain, args=(proc.stdout,), daemon=True).start()
    wait_port(port)
    return proc


def stop_proc(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def open_stream(port, path):
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=15)
    conn.request("GET", path)
    resp = conn.getresponse()
    assert resp.status == 200, f"expected 200, got {resp.status}"
    return conn, resp


def read_stream_messages(resp, count, out_list):
    try:
        while len(out_list) < count:
            line = resp.readline()
            if not line:
                break
            text = line.decode("utf-8").strip()
            if not text:
                continue
            out_list.append(json.loads(text))
    except Exception:
        pass


def main():
    port = 18081
    tmp = tempfile.mkdtemp(prefix="prlab4_http_")
    data_dir = os.path.join(tmp, "data")
    broker = None
    try:
        broker = start_broker(port, data_dir)

        status, _, raw = request(port, "GET", "/topics")
        assert status == 200 and json.loads(raw) == []

        c1, r1 = open_stream(port, "/topics/grades/stream")
        c2, r2 = open_stream(port, "/topics/grades/stream")
        cn, rn = open_stream(port, "/topics/news/stream")

        g1, g2, gn = [], [], []
        t1 = threading.Thread(target=read_stream_messages, args=(r1, 40, g1), daemon=True)
        t2 = threading.Thread(target=read_stream_messages, args=(r2, 40, g2), daemon=True)
        tn = threading.Thread(target=read_stream_messages, args=(rn, 1, gn), daemon=True)
        t1.start()
        t2.start()
        tn.start()

        pub_ids = []
        pub_lock = threading.Lock()
        barrier = threading.Barrier(2)

        def publish_batch(name):
            barrier.wait()
            for i in range(20):
                st, _, body = request(port, "POST", "/topics/grades/messages", {"sender": name, "body": f"{name}-{i}"})
                assert st == 202, f"expected 202, got {st} {body}"
                msg = json.loads(body)
                with pub_lock:
                    pub_ids.append(msg["id"])

        p1 = threading.Thread(target=publish_batch, args=("Ana",))
        p2 = threading.Thread(target=publish_batch, args=("Ion",))
        p1.start()
        p2.start()
        p1.join()
        p2.join()

        assert sorted(pub_ids) == list(range(1, 41)), f"unexpected ids: {pub_ids}"

        t1.join(timeout=5)
        t2.join(timeout=5)
        assert [m["id"] for m in g1] == list(range(1, 41)), f"sub1 missed or out of order: {len(g1)}"
        assert [m["id"] for m in g2] == list(range(1, 41)), f"sub2 missed or out of order: {len(g2)}"
        assert len(gn) == 0, f"news subscriber received grades message: {gn}"

        c2.close()
        st, _, body = request(port, "POST", "/topics/grades/messages", {"sender": "teacher", "body": "after-disconnect"})
        assert st == 202 and json.loads(body)["id"] == 41

        g1_extra = []
        read_stream_messages(r1, 1, g1_extra)
        assert len(g1_extra) == 1 and g1_extra[0]["id"] == 41
        c1.close()
        cn.close()

        st, _, raw = request(port, "GET", "/topics")
        assert st == 200 and json.loads(raw) == [{"topic": "grades", "size": 41}]

        assert request(port, "POST", "/topics/grades/messages", b"not-json")[0] == 400
        assert request(port, "POST", "/topics/grades/messages", {"sender": "Ana"})[0] == 400
        assert request(port, "POST", "/topics/bad..topic/messages", {"sender": "Ana", "body": "hi"})[0] == 400
        assert request(port, "DELETE", "/topics")[0] == 405
        assert request(port, "GET", "/unknown")[0] == 404
        assert request(port, "POST", "/topics/grades/messages", {"sender": "Ana", "body": "x" * 70000})[0] == 400
        assert request(port, "GET", "/topics/grades/stream?after=abc")[0] == 400

        stop_proc(broker)
        broker = None

        with open(os.path.join(data_dir, "grades.json.tmp"), "w", encoding="utf-8") as f:
            f.write("{corrupt partial write")

        broker = start_broker(port, data_dir)
        st, _, raw = request(port, "GET", "/topics")
        assert st == 200 and json.loads(raw) == [{"topic": "grades", "size": 41}]

        st, _, body = request(port, "POST", "/topics/grades/messages", {"sender": "teacher", "body": "after-restart"})
        assert st == 202 and json.loads(body)["id"] == 42

        cr, rr = open_stream(port, "/topics/grades/stream?after=40")
        replayed = []
        read_stream_messages(rr, 2, replayed)
        assert [m["id"] for m in replayed] == [41, 42]
        cr.close()

        stop_proc(broker)
        broker = None

        broker = start_broker(port, data_dir, tokens=TOKENS_FILE)
        st, hdrs, _ = request(port, "POST", "/topics/grades/messages", {"sender": "stranger", "body": "hi"})
        assert st == 401 and "Bearer" in hdrs.get("WWW-Authenticate", "")

        st, hdrs, _ = request(port, "POST", "/topics/grades/messages", {"sender": "stranger", "body": "hi"},
                              headers={"Authorization": "Bearer unknown-tok"})
        assert st == 401 and "Bearer" in hdrs.get("WWW-Authenticate", "")

        st, _, _ = request(port, "POST", "/topics/orders/messages", {"sender": "teacher", "body": "hi"},
                           headers={"Authorization": "Bearer tok-teacher"})
        assert st == 403

        sub = subprocess.Popen(["dotnet", SUB_DLL, f"http://127.0.0.1:{port}", "grades"],
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        time.sleep(0.8)
        pub = subprocess.run(["dotnet", PUB_DLL, f"http://127.0.0.1:{port}", "grades", "teacher", "tok-teacher"],
                             input="Lab 3 grades are online\n", capture_output=True, text=True, timeout=10)
        assert pub.returncode == 0 and "sent #43" in pub.stdout, f"pub failed: {pub.stdout} {pub.stderr}"

        time.sleep(0.5)
        stop_proc(sub)
        sub_out, _ = sub.communicate(timeout=5)
        assert "[grades] teacher: Lab 3 grades are online" in sub_out, f"unexpected subscriber output: {sub_out!r}"

        with open(os.path.join(data_dir, "broker.log"), encoding="utf-8") as f:
            log_text = f.read()
        assert "202 accepted" in log_text and "delivered" in log_text and "401 unauthorized" in log_text and "403 forbidden" in log_text

        print("PART 1 HTTP TESTS PASSED")
    finally:
        if broker is not None:
            stop_proc(broker)
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()
