#!/usr/bin/env python3
"""Works the window of macOS as VoiceOver does: tests/window/form.bs with tests/window/voice.m linked into it. On Linux GNUstep takes
the place of Cocoa, which shows that runtime/win/cocoa.h compiles, opens a window and explains it; pictures and keys need a Mac."""
import glob, os, shutil, subprocess, sys, tempfile
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
bsharp = os.environ.get("BSHARP") or os.path.join(root, "bsharp")
mac = sys.platform == "darwin"
# The build calls this in place of Clang: it adds the reader to the program and, away from a Mac, compiles the window for Cocoa.
place = os.path.join(root, "out", "run-cocoa"); wrapper = os.path.join(place, "clang")
objc, libraries = [], []
if not mac:
    gcc = sorted(glob.glob("/usr/lib/gcc/*/*/include/objc"))
    if not gcc or not os.path.isdir("/usr/include/GNUstep/AppKit"): sys.exit("needs libgnustep-gui-dev and gobjc")
    # Only the headers of Objective-C: the others of GCC would hide Clang's.
    os.makedirs(os.path.join(place, "include"), exist_ok=True)
    if not os.path.exists(os.path.join(place, "include", "objc")): os.symlink(gcc[-1], os.path.join(place, "include", "objc"))
    objc = ["-D__APPLE__", "-U__linux__", "-fobjc-runtime=gcc", "-fobjc-exceptions", "-fexceptions", "-fconstant-string-class=NSConstantString", "-I" + os.path.join(root, "tests/window/gnustep"), "-I" + os.path.join(place, "include"), "-I/usr/include/GNUstep"]
    libraries = ["-L" + os.path.dirname(os.path.dirname(gcc[-1])), "-lgnustep-gui", "-lgnustep-base", "-lobjc"]
script = f"""#!{sys.executable}
import os, sys
a = sys.argv[1:]
if "-c" not in a: a += [{os.path.join(place, "voice.o")!r}, *{libraries!r}]
elif os.path.basename(a[a.index("-c") + 1]) == "win.c" and not {mac}: a = ["-x", "objective-c", *{objc!r}, "-w", *a]
os.execvp("clang", ["clang", *a])
"""
os.makedirs(place, exist_ok=True)
if not os.path.exists(wrapper) or open(wrapper).read() != script:
    with open(wrapper, "w") as f: f.write(script)
    os.chmod(wrapper, 0o755)
work = tempfile.mkdtemp(prefix="cocoa"); exe = os.path.join(work, "form"); screen = None
def sh(*args, **more):
    r = subprocess.run(args, capture_output=True, text=True, **more)
    if r.returncode: sys.exit(r.stdout + r.stderr)
try:
    sh("clang", "-g", "-w", *objc, "-c", os.path.join(root, "tests/window/voice.m"), "-o", os.path.join(place, "voice.o"))
    sh(bsharp, "build", os.path.join(root, "tests/window/form.bs"), "-o", exe, env={**os.environ, "BSHARP_CC": wrapper})
    env = {**os.environ, "HOME": work}
    if not mac:
        r, w = os.pipe(); screen = subprocess.Popen(["Xvfb", "-displayfd", str(w), "-screen", "0", "900x900x24"], pass_fds=[w], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL); os.close(w)
        with os.fdopen(r) as f: env["DISPLAY"] = ":" + f.readline().strip()
    p = subprocess.run([exe], env=env, capture_output=True, text=True, timeout=120)
    ok = p.returncode == 0 and "good" in p.stdout
    print("ok   voice" if ok else f"FAIL voice ({p.returncode})\n" + p.stdout + p.stderr[-6000:])
    if "-v" in sys.argv: print(p.stdout)
    sys.exit(not ok)
finally:
    if screen: screen.terminate(); screen.wait()
    shutil.rmtree(work, ignore_errors=True)
