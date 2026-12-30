#!/usr/bin/env python3
"""Runs every test suite, or the given ones, several at once, and prints what failed.

BSHARP names the compiler to test. Without it, one is built ahead of time, because the suites start it hundreds of times.
A suite that this machine cannot run is reported as skipped; --require makes that a failure, which is how CI
notices a missing tool. --except NAME leaves a suite out."""
import argparse, concurrent.futures as futures, glob, os, pathlib, platform, shutil, subprocess, sys, time
root = pathlib.Path(__file__).resolve().parent.parent
os.chdir(root)
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
mac, windows = sys.platform == "darwin", os.name == "nt"
python = sys.executable

def output(*args):
    try: return subprocess.run(args, capture_output=True, text=True, shell=windows and args[0] == "npm").stdout
    except OSError: return ""

def build():
    arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
    out = root / "src/compiler/bin/tested"
    r = subprocess.run(["dotnet", "publish", "src/compiler", "-c", "Release", "-r", f"{'win' if windows else 'osx' if mac else 'linux'}-{arch}", "--self-contained", "false",
        "-p:PublishReadyToRun=true", "-o", str(out), "-v", "q", "-nologo"], capture_output=True, text=True)
    if r.returncode: sys.exit("\n".join(sorted({l.strip() for l in r.stdout.splitlines() if " error " in l}))[:4000] or r.stdout + r.stderr)
    return str(out / ("BSharp.Compiler.exe" if windows else "BSharp.Compiler"))

def missing(*tools):
    absent = [t for t in tools if not shutil.which(t)]
    return "needs " + ", ".join(absent) if absent else None

def wasi(): return missing("wasm-opt") if os.path.isdir("/usr/include/wasm32-wasi") or os.environ.get("WASI_SDK_PATH") else "needs the WASI libraries"
def dotnet(): return None if "Microsoft.AspNetCore.App 10" in output("dotnet", "--list-runtimes") else "needs ASP.NET Core 10"
def postgres():
    if windows: return "needs a Unix system"
    return missing("openssl") or (None if shutil.which("initdb") or glob.glob("/usr/lib/postgresql/*/bin/initdb") or os.environ.get("PG_BIN") else "needs PostgreSQL")
def wine():
    if windows: return "the other suites already run on Windows"
    # The first start of Wine prints what it sets up.
    if shutil.which("wine"): os.environ["WINEDEBUG"] = "-all"; output("wineboot", "-i")
    return missing("wine") or (None if os.path.isdir("/usr/x86_64-w64-mingw32") else "needs MinGW-w64")
def window():
    if sys.platform != "linux": return "drives an X server, so it needs Linux"
    return missing("Xvfb", "xdotool", "xclip", "setxkbmap", "xrdb", "import")
def cocoa():
    if sys.platform == "darwin": return None
    if windows: return "needs a Mac, or GNUstep on Linux"
    return missing("Xvfb", "clang") or (None if glob.glob("/usr/lib/GNUstep/Bundles/libgnustep-back*") and os.path.isdir("/usr/include/GNUstep/AppKit") and glob.glob("/usr/lib/gcc/*/*/include/objc") else "needs libgnustep-gui-dev, gnustep-back0.30-cairo and gobjc")
def web():
    if missing("npm", "node"): return missing("npm", "node")
    return wasi() or (None if os.path.isdir(os.path.join(output("npm", "root", "-g").strip(), "playwright")) else "needs Playwright")

suites = {
    "corlib": (["BSHARP", "corlib"], None),
    "programs": ([python, "eng/run-tests.py"], None),
    "errors": ([python, "eng/run-errors.py"], None),
    "guide": ([python, "eng/run-guide.py"], None),
    "library": (["BSHARP", "test", "tests/lib", "--all"], None),
    "testing": ([python, "eng/run-testing.py"], None),
    "postgres": (["bash", "eng/postgres-tests.sh"], postgres),
    "cli": ([python, "tests/cli/run.py"], None),
    "tools": (["bash", "eng/run-tools.sh"], lambda: "the debugger's tests need a Unix system" if windows else None if any(shutil.which(l) for l in ("lldb-dap", "lldb", "lldb-18")) else "needs LLDB"),
    "tty": ([python, "eng/run-tty.py"], lambda: "Windows has no pseudo-terminal devices" if windows else None),
    "window": ([python, "eng/run-window.py"], window),
    "window-windows": ([python, "eng/run-uia.py"], lambda: wine() or missing("Xvfb", "x86_64-w64-mingw32-gcc")),
    "window-macos": ([python, "eng/run-cocoa.py"], cocoa),
    "text": ([python, "eng/run-text.py"], lambda: missing("hb-shape", "clang") or (None if sys.platform == "linux" else "compares with the fonts of Linux")),
    "wasm": ([python, "eng/run-tests.py", "-w"], lambda: wasi() or missing("node")),
    "testing-wasm": ([python, "eng/run-testing.py", "-w"], lambda: wasi() or missing("node")),
    "testing-windows": ([python, "eng/run-testing.py", "-W"], wine),
    "windows": ([python, "eng/run-tests.py", "-W"], wine),
    "windows-library": (["BSHARP", "test", "--windows", "tests/lib", "--all"], wine),
    "web": (["node", "eng/run-web.mjs"], web),
    "dotnet": ([python, "eng/run-tests.py", "-d", "tests/dotnet"], dotnet),
    "dotnet-library": (["BSHARP", "test", "tests/dotnet/tests", "--all"], dotnet),
}
a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
a.add_argument("suites", nargs="*", metavar="SUITE", help=", ".join(suites)); a.add_argument("--except", action="append", default=[], dest="without", metavar="SUITE"); a.add_argument("--require", action="store_true")
a = a.parse_args()
for name in a.suites + a.without:
    if name not in suites: sys.exit(f"there is no suite `{name}`; there are {', '.join(suites)}")

if os.environ.get("BSHARP"): os.environ["BSHARP"] = os.path.abspath(os.environ["BSHARP"]) # an installed compiler brings its own library
else: os.environ["BSHARP"] = build(); os.environ["BSHARP_HOME"] = str(root)

def run(name):
    command, needs = suites[name]
    if needs and (why := needs()): return name, "skip", why, 0
    started = time.time()
    r = subprocess.run([os.environ["BSHARP"] if c == "BSHARP" else c for c in command], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
    text = r.stdout.decode("utf-8", "replace")
    bad = r.returncode != 0 or any(l.startswith("FAIL") for l in text.splitlines())
    return name, "FAIL" if bad else "ok", "\n".join(l for l in text.splitlines() if not l.startswith("ok ")), time.time() - started

failed = []
# These talk to a screen or a browser and notice a slow machine, so they wait until the others are done.
interactive = ("tty", "window", "web")
chosen = [s for s in (a.suites or suites) if s not in a.without]
for group in ([s for s in chosen if s not in interactive], [s for s in chosen if s in interactive]):
    with futures.ThreadPoolExecutor(max(2, (os.cpu_count() or 2) - 1)) as pool:
        for job in futures.as_completed([pool.submit(run, s) for s in group]):
            name, state, text, took = job.result()
            print(f"{state:4} {name}" + (f" ({text})" if state == "skip" else f" ({took:.0f} s)"), flush=True)
            if state == "FAIL": print("\n".join("     " + l for l in text.splitlines()[:int(os.environ.get("LINES_SHOWN", 80))]), flush=True)
            if state == "FAIL" or state == "skip" and a.require: failed.append(name)
sys.exit(f"failed: {', '.join(failed)}" if failed else 0)
