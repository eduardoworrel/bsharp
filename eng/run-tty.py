#!/usr/bin/env python3
"""Runs programs on a real pseudo-terminal: keys must reach them and the terminal must come back as it was."""
import fcntl, os, pty, select, signal, struct, subprocess, sys, tempfile, termios, time
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
bsharp = os.environ.get("BSHARP") or root + "/bsharp"

def play(cmd, steps):
    """steps: bytes to type, or a signal to send. Returns output, wait status and whether the modes were restored."""
    parent, child = pty.openpty()
    fcntl.ioctl(child, termios.TIOCSWINSZ, struct.pack("HHHH", 20, 70, 0, 0))
    before = termios.tcgetattr(child)
    p = subprocess.Popen(cmd, stdin=child, stdout=child, stderr=child, start_new_session=True, env={**os.environ, "TERM": "xterm-256color"})
    out = b""
    def pump(until, limit=5.0):
        nonlocal out
        end = time.time() + limit
        while time.time() < end and not until():
            if select.select([parent], [], [], 0.05)[0]: out += os.read(parent, 65536)
    pump(lambda: b"\x1b[?2026l" in out)
    for s in steps:
        mark = len(out)
        if isinstance(s, int): p.send_signal(s)
        else: os.write(parent, s)
        pump(lambda: b"\x1b[?2026l" in out[mark:] or p.poll() is not None)
    pump(lambda: p.poll() is not None)
    pump(lambda: False, 0.1)
    if p.poll() is None: p.kill(); return out, None, False
    return out, p.returncode, termios.tcgetattr(child) == before

bad = 0
def check(name, ok, out):
    global bad
    print("ok  " if ok else "FAIL", name)
    if not ok: bad += 1; print(out[-300:])

OFF = b"\x1b[?25h\x1b[?1049l"
with tempfile.TemporaryDirectory() as tmp:
    crash = tmp + "/crash.bs"
    open(crash, "w").write('using System.UI;\nclass A : App<int> { public void View(mut Ui<int> ui) => ui.Button("x", 1); public mut void On(move int m, mut Commands<int> c) { var xs = new int[0]; xs[m] = 1; } }\nTerminalApp.Run(new A());\n')
    jobs = [subprocess.Popen([bsharp, "build", f, "-o", o]) for f, o in [(root + "/examples/ui/tasks.bs", tmp + "/tasks"), (crash, tmp + "/crash")]]
    if any(j.wait() for j in jobs): sys.exit(1)
    out, code, same = play([tmp + "/tasks"], [b"caf\xc3\xa9", b"\r", b"\x1b"])
    check("keys, drawing and leaving", code == 0 and same and "[ ] café".encode() in out and OFF in out, out)
    out, code, same = play([tmp + "/tasks"], [b"abc", signal.SIGTERM])
    check("a killed program restores the terminal", code == -signal.SIGTERM and same and OFF in out, out)
    out, code, same = play([tmp + "/crash"], [b"\t", b"\r"])
    check("a failed program restores it before the message", code == 101 and same and out.find(OFF) < out.find(b"panic: index 1"), out)
sys.exit(bad > 0)
