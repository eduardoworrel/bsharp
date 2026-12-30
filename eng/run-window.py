#!/usr/bin/env python3
"""Runs a window app on a virtual screen, as a person would: python3 eng/run-window.py
Needs Xvfb, xdotool, xclip, setxkbmap, xrdb and ImageMagick (apt: xvfb xdotool xclip x11-xkb-utils x11-xserver-utils imagemagick)."""
import ctypes, http.server, os, shutil, subprocess, sys, tempfile, threading, time

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
bsharp = os.environ.get("BSHARP") or root + "/bsharp"
missing = [t for t in ("Xvfb", "xdotool", "xclip", "setxkbmap", "xrdb", "import") if not shutil.which(t)]
if missing: sys.exit("missing programs: " + ", ".join(missing))
work = tempfile.mkdtemp(prefix="bsharp-window-")
exe = os.path.join(work, "probe")
built = subprocess.run([bsharp, "build", os.path.join(root, "tests/window/probe.bs"), "-o", exe, *sys.argv[1:]], capture_output=True, text=True)
if built.returncode: sys.exit(built.stdout + built.stderr)

read, write = os.pipe()
server = subprocess.Popen(["Xvfb", "-displayfd", str(write), "-screen", "0", "1200x900x24", "-nolisten", "tcp", "-noreset"], pass_fds=[write], stderr=subprocess.DEVNULL)
os.close(write)
env = {**os.environ, "DISPLAY": ":" + os.read(read, 16).decode().strip(), "LANG": "pt_BR.UTF-8", "LC_ALL": "C.UTF-8"}
failures = 0

def run(*args, **more): return subprocess.run(args, env=env, capture_output=True, text=True, timeout=20, **more).stdout
def key(*names): run("xdotool", "key", *names)

def ask_to_close(window):
    """What a window manager sends when the person presses the close button."""
    x = ctypes.CDLL("libX11.so.6")
    x.XOpenDisplay.restype = ctypes.c_void_p; x.XInternAtom.restype = ctypes.c_ulong
    d = ctypes.c_void_p(x.XOpenDisplay(env["DISPLAY"].encode()))
    event = (ctypes.c_long * 24)()
    atom = lambda name: x.XInternAtom(d, name, 0)
    event[0], event[4], event[5], event[6], event[7] = 33, int(window), atom(b"WM_PROTOCOLS"), 32, atom(b"WM_DELETE_WINDOW")
    x.XSendEvent(d, ctypes.c_ulong(int(window)), 0, ctypes.c_long(0), event)
    x.XCloseDisplay(d)

class App:
    def __init__(self, dpi=96, **extra):
        run("xrdb", "-merge", input=f"Xft.dpi: {dpi}\n")
        self.p = subprocess.Popen([exe], env={**env, **extra}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        self.w = ""
        end = time.time() + 10
        while not self.w and time.time() < end: self.w = run("xdotool", "search", "--name", "^probe").split("\n")[0]; time.sleep(0.05)
        run("xdotool", "windowfocus", "--sync", self.w)
    def title(self): return run("xdotool", "getwindowname", self.w).strip()
    def until(self, want):
        end = time.time() + 20  # only a failure waits this long
        while time.time() < end:
            if want in self.title(): return
            time.sleep(0.03)
        raise AssertionError(f"wanted {want!r}, the window says {self.title()!r}")
    def pixel(self, x, y): return run("import", "-window", self.w, "-crop", f"1x1+{x}+{y}", "-depth", "8", "txt:-").split("#")[-1][:6]
    def end(self):
        out, _ = self.p.communicate(timeout=10)
        assert self.p.returncode == 0 and out.strip().endswith("closed"), f"exit {self.p.returncode}: {out}"

def typing(a):
    key("a", "shift+b", "1"); a.until("[aB1]")
    key("BackSpace", "Left", "x"); a.until("[axB]")
    key("shift+Home", "Delete"); a.until("[B]")
def accents(a):
    run("setxkbmap", "br")
    key("ccedilla"); key("dead_tilde", "a"); key("dead_acute", "E"); key("dead_acute", "c"); a.until("[çãÉ")
    run("xdotool", "keydown", "ISO_Level3_Shift", "key", "2", "keyup", "ISO_Level3_Shift"); a.until("²]")
def alphabets(a):
    run("setxkbmap", "ru")
    key("41"); a.until("[а]")
    key("ctrl+45"); a.until("keys=1")
def clipboard(a):
    subprocess.run(["xclip", "-selection", "clipboard", "-i"], env=env, input="from ação", text=True, timeout=10)
    key("ctrl+v"); a.until("[from ação]")
    key("End", "x", "ctrl+b"); a.until("[from açãox]"); time.sleep(0.2)
    got = run("xclip", "-selection", "clipboard", "-o"); assert got == "from açãox", got
    key("ctrl+a", "ctrl+v"); a.until("[from açãox]")
def long_paste(a):
    text = "x" * 700_000 + "end"
    subprocess.run(["xclip", "-selection", "clipboard", "-i"], env=env, input=text, text=True, timeout=10)
    key("ctrl+v"); a.until("xxx"); key("End"); key("ctrl+BackSpace"); a.until("[]")
def mouse(a):
    run("xdotool", "mousemove", "--window", a.w, "200", "60", "click", "1"); a.until("presses=1")
    run("xdotool", "mousedown", "1", "mousemove", "--window", a.w, "200", "200", "mouseup", "1"); time.sleep(0.2); a.until("presses=1")
    run("xdotool", "mousemove", "--window", a.w, "200", "60", "click", "1"); a.until("ticks=5")
def picture(a):
    # The field, the button under the pointer or not, and the empty room.
    run("xdotool", "mousemove", "--window", a.w, "390", "290"); time.sleep(0.2)
    assert a.pixel(390, 250) == "FFFFFF", a.pixel(390, 250)
    assert a.pixel(20, 60) == "ECEEF2", a.pixel(20, 60)
    assert a.pixel(0, 20) == "2F6FDE", a.pixel(0, 20)
    run("xdotool", "mousemove", "--window", a.w, "200", "60"); time.sleep(0.2)
    assert a.pixel(20, 60) == "E0E3E9", a.pixel(20, 60)
def resizing(a):
    run("xdotool", "windowsize", "--sync", a.w, "900", "600"); time.sleep(0.3)
    assert a.pixel(880, 60) == "ECEEF2" and a.pixel(880, 590) == "FFFFFF", a.pixel(880, 60) + a.pixel(880, 590)
def dense(a):
    assert "Width: 800" in run("xdotool", "getwindowgeometry", "--shell", a.w).replace("WIDTH=", "Width: ")
    assert a.pixel(20, 120) == "ECEEF2", a.pixel(20, 120)
may_answer = threading.Event()
class Echo(http.server.BaseHTTPRequestHandler):
    def do_POST(self):
        body = self.rfile.read(int(self.headers["Content-Length"])).decode()
        may_answer.wait(30)
        self.send_response(201); self.end_headers(); self.wfile.write(f"{self.path} {body}".encode())
    def log_message(self, *_): pass
def requests(a):
    server = http.server.HTTPServer(("127.0.0.1", 0), Echo)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    run("xdotool", "type", f"http://127.0.0.1:{server.server_port}/there"); a.until("/there]")
    key("ctrl+l"); key("ctrl+k"); a.until("keys=1 ")
    assert "201" not in a.title()  # the window did not wait for the answer
    may_answer.set(); a.until('201:/there {"q": 1}')
    server.shutdown(); server.server_close()
    key("ctrl+l"); a.until(" 0:")
def dark(a): assert a.pixel(390, 250) == "16181C", a.pixel(390, 250)

tests = [(typing, {}), (accents, {}), (alphabets, {}), (clipboard, {}), (long_paste, {}), (mouse, {}), (picture, {}), (resizing, {}), (requests, {}), (dense, {"dpi": 192}), (dark, {"GTK_THEME": "Adwaita-dark"})]
try:
    for test, options in tests:
        run("setxkbmap", "us")
        a = App(**options)
        try:
            test(a)
            # Half of the windows are closed by the person and half by the app.
            if tests.index((test, options)) & 1: ask_to_close(a.w)
            else: key("Escape")
            a.end()
            print("ok  ", test.__name__)
        except Exception as e:
            failures += 1
            print("FAIL", test.__name__, e)
            a.p.kill()
    without = subprocess.run([exe], env={k: v for k, v in env.items() if k != "DISPLAY"}, capture_output=True, text=True, timeout=10)
    ok = without.returncode == 0 and "no screen" in without.stdout
    print("ok  " if ok else "FAIL", "no screen"); failures += not ok
finally:
    server.terminate()
    shutil.rmtree(work)
sys.exit(failures > 0)
