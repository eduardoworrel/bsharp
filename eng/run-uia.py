#!/usr/bin/env python3
"""Reads and works a window of Windows as a screen reader does, in Wine: tests/window/form.bs, with tests/window/uia.c first as another
program that asks UI Automation, then in the place of UI Automation itself."""
import os, shutil, subprocess, sys, tempfile
root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
work = tempfile.mkdtemp(prefix="uia"); source = os.path.join(root, "tests/window/uia.c")
def sh(*args):
    r = subprocess.run(args, capture_output=True, text=True)
    if r.returncode: sys.exit(r.stdout + r.stderr)
r, w = os.pipe(); screen = subprocess.Popen(["Xvfb", "-displayfd", str(w), "-screen", "0", "900x900x24"], pass_fds=[w], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL); os.close(w)
with os.fdopen(r) as f: display = ":" + f.readline().strip()
# Wine stops when its environment is long. Its programs share the first screen they met, so this one gets a system of its own.
env = {"HOME": os.environ["HOME"], "PATH": "/usr/bin:/bin", "DISPLAY": display, "WINEDEBUG": "-all", "WINEPREFIX": os.path.join(work, "wine")}
def wine(name, folder, **more): return subprocess.Popen(["wine", name], cwd=folder, env={**env, **more}, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
def show(name, ok, said):
    print("ok  " if ok else "FAIL", name, "" if ok and "-v" not in sys.argv else "\n" + said, flush=True); return not ok
failures = 0
try:
    core = os.path.join(work, "core"); os.mkdir(core)
    sh(os.environ.get("BSHARP") or os.path.join(root, "bsharp"), "build", "--windows", os.path.join(root, "tests/window/form.bs"), "-o", os.path.join(work, "form.exe"))
    shutil.copy(os.path.join(work, "form.exe"), core)
    gcc = ["x86_64-w64-mingw32-gcc", "-O1", source]; libraries = ["-lole32", "-loleaut32", "-luuid"]
    sh(*gcc, "-o", os.path.join(work, "uia.exe"), *libraries); sh(*gcc, "-DCORE", "-shared", "-o", os.path.join(core, "uiautomationcore.dll"), *libraries)

    subprocess.run(["wineboot", "-i"], env={**env, "WINEDLLOVERRIDES": "mscoree,mshtml="}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    form = wine("form.exe", work); reader = wine("uia.exe", work)
    said = reader.communicate(timeout=90)[0]; form.terminate(); form.wait()
    wanted = ["50032 'form [", "50020 'A form' seen", "50004 'Your name' seen", "50002 'I agree' seen", "50015 'volume' seen", "50007 'Row 2' seen", "50000 'Ask' seen"]
    failures += show("from another program", reader.returncode == 0 and all(l in said for l in wanted), said)

    form = wine("form.exe", core, WINEDLLOVERRIDES="uiautomationcore=n"); said = form.communicate(timeout=90)[0]
    with open(os.path.join(core, "uia.log")) as f: said += f.read()
    failures += show("in its process", form.returncode == 0 and said.endswith("good\n"), said)
finally:
    subprocess.run(["wineserver", "-k"], env=env)
    screen.terminate(); screen.wait(); shutil.rmtree(work, ignore_errors=True)
sys.exit(failures > 0)
