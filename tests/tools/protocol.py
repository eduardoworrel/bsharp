"""Client side of the Content-Length framed JSON protocols (LSP and DAP), for tests."""
import json, os, queue, subprocess, threading

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))


class Stream:
    def __init__(self, command, cwd=None):
        self.process = subprocess.Popen([os.path.join(ROOT, "bsharp"), *command], stdin=subprocess.PIPE, stdout=subprocess.PIPE, cwd=cwd)
        self.messages = queue.Queue()
        threading.Thread(target=self._read, daemon=True).start()

    def _read(self):
        out = self.process.stdout
        while True:
            length = None
            while True:
                line = out.readline()
                if not line:
                    self.messages.put(None)
                    return
                line = line.strip()
                if not line:
                    break
                if line.lower().startswith(b"content-length:"):
                    length = int(line.split(b":")[1])
            self.messages.put(json.loads(out.read(length)))

    def send(self, message):
        body = json.dumps(message).encode()
        self.process.stdin.write(b"Content-Length: %d\r\n\r\n" % len(body) + body)
        self.process.stdin.flush()

    def receive(self, timeout=60):
        m = self.messages.get(timeout=timeout)
        if m is None:
            raise EOFError("the server closed the stream")
        return m


CASES = []


def test(f):
    CASES.append(f)
    return f


def run(argv, setup):
    """Runs the registered tests, or those whose name contains an argument."""
    import time, traceback
    failed = 0
    with_state = setup()
    for f in CASES:
        name = f.__name__.replace("_", " ")
        if argv and not any(a in f.__name__ for a in argv):
            continue
        start = time.time()
        try:
            f(with_state)
            print(f"ok   {name} ({time.time() - start:.2f}s)")
        except Exception:
            failed += 1
            print(f"FAIL {name}\n" + "".join("     " + l + "\n" for l in traceback.format_exc().strip().split("\n")[-(14 if "Empty" in traceback.format_exc() else 8):]), end="")
    return failed
