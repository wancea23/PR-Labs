import os
import shutil
import subprocess
import tempfile
import threading
import time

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


BROKER_DLL = find_dll("GrpcBroker")
PUB_DLL = find_dll("GrpcPublisher")
SUB_DLL = find_dll("GrpcSubscriber")
TOKENS_FILE = os.path.join(ROOT, "tokens.txt")


def drain(pipe):
    for _ in pipe:
        pass


def start_broker(port, data_dir, tokens=None):
    cmd = ["dotnet", BROKER_DLL, str(port), "--data", data_dir]
    if tokens:
        cmd += ["--tokens", tokens]
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    deadline = time.time() + 10
    while time.time() < deadline:
        line = proc.stdout.readline()
        if "grpc listening on port" in line:
            threading.Thread(target=drain, args=(proc.stdout,), daemon=True).start()
            return proc
        if proc.poll() is not None:
            raise RuntimeError(f"GrpcBroker exited early ({proc.returncode}): {line}")
    raise RuntimeError("GrpcBroker did not start in time")


def stop_proc(proc):
    if proc.poll() is None:
        proc.terminate()
        try:
            proc.wait(timeout=5)
        except subprocess.TimeoutExpired:
            proc.kill()
            proc.wait()


def run_pub(port, topic, user, lines, token=None):
    cmd = ["dotnet", PUB_DLL, f"http://127.0.0.1:{port}", topic, user]
    if token:
        cmd.append(token)
    return subprocess.run(cmd, input="\n".join(lines) + "\n", capture_output=True, text=True, timeout=15)


def main():
    port = 15051
    tmp = tempfile.mkdtemp(prefix="prlab4_grpc_")
    data_dir = os.path.join(tmp, "data")
    broker = None
    sub1 = None
    sub2 = None
    sub_news = None
    try:
        broker = start_broker(port, data_dir)

        sub1 = subprocess.Popen(["dotnet", SUB_DLL, f"http://127.0.0.1:{port}", "grades"],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        sub2 = subprocess.Popen(["dotnet", SUB_DLL, f"http://127.0.0.1:{port}", "grades"],
                                stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        sub_news = subprocess.Popen(["dotnet", SUB_DLL, f"http://127.0.0.1:{port}", "news"],
                                    stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        time.sleep(1.0)

        p1 = subprocess.Popen(["dotnet", PUB_DLL, f"http://127.0.0.1:{port}", "grades", "Ana"],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        p2 = subprocess.Popen(["dotnet", PUB_DLL, f"http://127.0.0.1:{port}", "grades", "Ion"],
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)

        p1_out, _ = p1.communicate("ana-1\nana-2\nana-3\n", timeout=10)
        p2_out, _ = p2.communicate("ion-1\nion-2\nion-3\n", timeout=10)
        assert p1.returncode == 0 and p2.returncode == 0

        ids = []
        for line in (p1_out + p2_out).splitlines():
            if line.startswith("sent #"):
                ids.append(int(line.split("#")[1]))
        assert sorted(ids) == [1, 2, 3, 4, 5, 6], f"unexpected ids: {ids}"

        time.sleep(0.8)
        stop_proc(sub2)
        sub2_out, _ = sub2.communicate(timeout=5)
        sub2 = None

        r_after = run_pub(port, "grades", "teacher", ["Lab 3 grades are online"])
        assert "sent #7" in r_after.stdout, f"expected #7: {r_after.stdout} {r_after.stderr}"

        bad = run_pub(port, "bad..topic", "teacher", ["fail"])
        assert "InvalidArgument" in bad.stderr

        time.sleep(0.5)
        stop_proc(sub1)
        sub1_out, _ = sub1.communicate(timeout=5)
        sub1 = None
        stop_proc(sub_news)
        news_out, _ = sub_news.communicate(timeout=5)
        sub_news = None

        assert "[grades] teacher: Lab 3 grades are online" in sub1_out
        assert len(sub1_out.strip().splitlines()) == 7, f"sub1 got {sub1_out!r}"
        assert len(sub2_out.strip().splitlines()) == 6, f"sub2 got {sub2_out!r}"
        assert news_out.strip() == "", f"news got unexpected output: {news_out!r}"

        stop_proc(broker)
        broker = None

        broker = start_broker(port, data_dir)
        r_restart = run_pub(port, "grades", "teacher", ["after-restart"])
        assert "sent #8" in r_restart.stdout, f"expected #8 after restart: {r_restart.stdout} {r_restart.stderr}"

        replay = subprocess.Popen(["dotnet", SUB_DLL, f"http://127.0.0.1:{port}", "grades", "--from", "0"],
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        replayed = []
        deadline = time.time() + 10
        while len(replayed) < 8 and time.time() < deadline:
            ln = replay.stdout.readline()
            if not ln:
                break
            replayed.append(ln.strip())
        stop_proc(replay)
        assert len(replayed) == 8, f"expected 8 replayed lines, got {len(replayed)}: {replayed!r}"

        stop_proc(broker)
        broker = None

        broker = start_broker(port, data_dir, tokens=TOKENS_FILE)
        no_tok = run_pub(port, "grades", "stranger", ["blocked"])
        assert "Unauthenticated" in no_tok.stderr, f"expected Unauthenticated: {no_tok.stderr}"

        bad_tok = run_pub(port, "grades", "stranger", ["blocked"], token="wrong")
        assert "Unauthenticated" in bad_tok.stderr, f"expected Unauthenticated: {bad_tok.stderr}"

        wrong_topic = run_pub(port, "orders", "teacher", ["blocked"], token="tok-teacher")
        assert "PermissionDenied" in wrong_topic.stderr, f"expected PermissionDenied: {wrong_topic.stderr}"

        good_tok = run_pub(port, "grades", "teacher", ["authorized"], token="tok-teacher")
        assert "sent #9" in good_tok.stdout, f"expected sent #9: {good_tok.stdout} {good_tok.stderr}"

        with open(os.path.join(data_dir, "broker.log"), encoding="utf-8") as f:
            log_text = f.read()
        assert "ok queued" in log_text and "delivered" in log_text and "Unauthenticated" in log_text and "PermissionDenied" in log_text

        print("PART 2 GRPC TESTS PASSED")
    finally:
        for p in (sub1, sub2, sub_news, broker):
            if p is not None:
                stop_proc(p)
        shutil.rmtree(tmp, ignore_errors=True)


if __name__ == "__main__":
    main()
