#!/usr/bin/env python3
"""Runs every test suite, or the given ones, several at once, and prints what failed.

BSHARP names the compiler to test. Without it, one is built ahead of time, because the suites start it hundreds of times.
A suite that this machine cannot run is reported as skipped; --require makes that a failure, which is how CI
notices a missing tool. --except NAME leaves a suite out. --system windows-x64 or linux-arm64 tests the package of that system in an emulator, with the suites that work there."""
import argparse, concurrent.futures as futures, functools, glob, os, pathlib, platform, shutil, subprocess, sys, time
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
@functools.cache
def keep_wine():
    """Sets Wine up and keeps it running until the suites are done. The first program would start its services otherwise, and since they
    inherit its output, whoever reads that output would wait until no Windows program runs any more."""
    os.environ["WINEDEBUG"] = "-all"
    os.environ.pop("TMPDIR", None) # Wine does not start with one of Linux
    output("wineboot", "-i")
    kept = subprocess.Popen(["wine", "cmd"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    kept.stdout.readline() # it is up; it ends when its input closes, so with this script at the latest
    return kept
def wine():
    if windows: return "the other suites already run on Windows"
    if shutil.which("wine"): keep_wine()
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
    "migrate": ([python, "eng/run-migrate.py"], lambda: dotnet()),
    "library": (["BSHARP", "test", "tests/lib", "--all"], None),
    "sanitize": ([python, "eng/run-tests.py", "-s"], lambda: "the sanitizers need a Unix system" if windows else None),
    "sanitize-library": (["BSHARP", "test", "tests/lib", "--sanitize", "--all"], lambda: "the sanitizers need a Unix system" if windows else None),
    "cinnabar": (["BSHARP", "test", "apps/cinnabar", "--all"], None),
    "release": ([python, "eng/run-tests.py", "-r"], None), # optimised programs have an allocator of their own
    "release-library": (["BSHARP", "test", "tests/lib", "--release", "--all"], None),
    "packages": (["BSHARP", "test", "packages/jotter", "--all"], None),
    "testing": ([python, "eng/run-testing.py"], None),
    "postgres": (["bash", "eng/postgres-tests.sh"], postgres),
    "cli": ([python, "tests/cli/run.py"], None),
    "tools": (["bash", "eng/run-tools.sh"], lambda: "the debugger's tests need a Unix system" if windows else None if any(shutil.which(l) for l in ("lldb-dap", "lldb", "lldb-18")) else "needs LLDB"),
    "tty": ([python, "eng/run-tty.py"], lambda: "Windows has no pseudo-terminal devices" if windows else None),
    "window": ([python, "eng/run-window.py"], window),
    "window-windows": ([python, "eng/run-uia.py"], lambda: wine() or missing("Xvfb", "x86_64-w64-mingw32-gcc")),
    "window-macos": ([python, "eng/run-cocoa.py"], cocoa),
    "text": ([python, "eng/run-text.py"], lambda: missing("hb-shape", "clang") or (None if sys.platform == "linux" else "compares with the fonts of Linux")),
    "vscode": ([python, "eng/run-vscode.py"], lambda: missing("npm", "node")),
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
a.add_argument("suites", nargs="*", metavar="SUITE", help=", ".join(suites)); a.add_argument("--except", action="append", default=[], dest="without", metavar="SUITE"); a.add_argument("--require", action="store_true"); a.add_argument("--system", choices=["windows-x64", "linux-arm64"])
a = a.parse_args()
if a.system:
    r = subprocess.run([python, "eng/foreign.py", a.system], stdout=subprocess.PIPE, text=True)
    if r.returncode: sys.exit(r.returncode)
    os.environ["BSHARP"], os.environ["BSHARP_EMULATED"] = r.stdout.strip(), a.system
    if a.system == "windows-x64": keep_wine()
    a.suites = a.suites or ["corlib", "programs", "errors", "library", "guide", "testing"]
for name in a.suites + a.without:
    if name not in suites: sys.exit(f"there is no suite `{name}`; there are {', '.join(suites)}")

if os.environ.get("BSHARP"): os.environ["BSHARP"] = os.path.abspath(os.environ["BSHARP"]) # an installed compiler brings its own library
else: os.environ["BSHARP"] = build(); os.environ["BSHARP_HOME"] = str(root)

def run(name):
    command, needs = suites[name]
    if absent[name]: return name, "skip", absent[name], 0
    started = time.time()
    r = subprocess.run([os.environ["BSHARP"] if c == "BSHARP" else c for c in command], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
    text = r.stdout.decode("utf-8", "replace")
    failures = [l for l in text.splitlines() if l.startswith("FAIL")]
    bad = r.returncode != 0 or failures
    # qemu says that a program started even when there is no such program.
    if name == "library" and os.environ.get("BSHARP_EMULATED") == "linux-arm64" and failures == ["FAIL running programs on the host"]: return name, "ok", "", time.time() - started
    return name, "FAIL" if bad else "ok", "\n".join(l for l in text.splitlines() if not l.startswith("ok ")), time.time() - started

failed = []
# These talk to a screen or a browser and notice a slow machine, so they wait until the others are done and run one at a time.
interactive = ("tty", "window", "web")
chosen = [s for s in (a.suites or suites) if s not in a.without]
absent = {s: suites[s][1] and suites[s][1]() for s in chosen}
for group, width in (([s for s in chosen if s not in interactive], max(2, (os.cpu_count() or 2) - 1)), ([s for s in chosen if s in interactive], 1)):
    with futures.ThreadPoolExecutor(width) as pool:
        for job in futures.as_completed([pool.submit(run, s) for s in group]):
            name, state, text, took = job.result()
            print(f"{state:4} {name}" + (f" ({text})" if state == "skip" else f" ({took:.0f} s)"), flush=True)
            if state == "FAIL": print("\n".join("     " + l for l in text.splitlines()[:int(os.environ.get("LINES_SHOWN", 80))]), flush=True)
            if state == "FAIL" or state == "skip" and a.require: failed.append(name)
sys.exit(f"failed: {', '.join(failed)}" if failed else 0)
