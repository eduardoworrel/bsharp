#!/usr/bin/env python3
"""Tests of the bsharp command. Run all, or give names: tests/cli/run.py packages_versions lint
Each test gets an empty folder and its own cache. BSHARP chooses the executable to test."""
import concurrent.futures, errno, os, pathlib, shutil, subprocess, sys, tempfile, time, traceback
HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
ROOT = HERE.parent.parent
BSHARP = os.environ.get("BSHARP") or str(ROOT / "bsharp")
RUNTIME_CACHE = pathlib.Path(tempfile.gettempdir()) / "bsharp-test-runtime"

class Box:
    """An empty folder with helpers to write files and run commands in it."""
    def __init__(self, path):
        self.path = pathlib.Path(path)
        self.env = dict(os.environ, BSHARP_CACHE=str(self.path / ".cache"), BSHARP_TOOLCHAIN="local", GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_SYSTEM=os.devnull,
                        GIT_AUTHOR_NAME="t", GIT_AUTHOR_EMAIL="t@t", GIT_COMMITTER_NAME="t", GIT_COMMITTER_EMAIL="t@t")
        # Runtime objects are the same for every test: compile them once.
        RUNTIME_CACHE.mkdir(exist_ok=True)
        (self.path / ".cache").mkdir()
        if os.name != "nt": (self.path / ".cache" / "runtime").symlink_to(RUNTIME_CACHE)
    def write(self, name, text):
        f = self.path / name
        f.parent.mkdir(parents=True, exist_ok=True)
        f.write_text(text, encoding="utf-8", newline="\n")
        return f
    def read(self, name): return (self.path / name).read_text(encoding="utf-8")
    def exec(self, args, cwd=".", env=None, code=0):
        for wait in [0.05, 0.2, 1, None]:
            try: r = subprocess.run(args, cwd=self.path / cwd, env={**self.env, **(env or {})}, capture_output=True, text=True, encoding="utf-8", timeout=180)
            except OSError as e:
                # A process that another test starts holds, until it runs its own program, the files this one was writing.
                if e.errno != errno.ETXTBSY or wait is None: raise
                time.sleep(wait)
            else: break
        out = (r.stdout + r.stderr).replace("\r\n", "\n")
        if code is not None and r.returncode != code: raise AssertionError(f"{' '.join(map(str, args))}: exit {r.returncode}, expected {code}\n{out}")
        return out
    def bsharp(self, *args, **more): return self.exec([BSHARP, *args], **more)
    def git(self, *args, cwd="."): return self.exec(["git", "-c", "init.defaultBranch=main", *args], cwd=cwd).strip()
    def repo(self, name, files, tag=None):
        """Commits files to a repository and returns its file:// address and commit."""
        d = self.path / name
        if not (d / ".git").exists(): d.mkdir(parents=True, exist_ok=True); self.git("init", "-q", cwd=name)
        for f, t in files.items(): self.write(f"{name}/{f}", t)
        self.git("add", "-A", cwd=name); self.git("commit", "-q", "-m", "x", cwd=name)
        if tag: self.git("tag", tag, cwd=name)
        return d.as_uri(), self.git("rev-parse", "HEAD", cwd=name)

def has(out, *parts):
    for p in parts: assert p in out, f"expected {p!r} in:\n{out}"
def lacks(out, *parts):
    for p in parts: assert p not in out, f"unexpected {p!r} in:\n{out}"

def main():
    tests = {}
    for f in sorted(HERE.glob("test_*.py")):
        m = __import__(f.stem)
        tests.update({n[5:]: getattr(m, n) for n in dir(m) if n.startswith("test_")})
    chosen = [n for n in tests if not sys.argv[1:] or any(a in n for a in sys.argv[1:])]
    def one(name):
        d = tempfile.mkdtemp(prefix="bsharp-cli-")
        try: tests[name](Box(d)); return None
        except Exception: return traceback.format_exc(limit=-3)
        finally: shutil.rmtree(d, ignore_errors=True)
    bad = 0
    alone = [n for n in chosen if n == "benchmark"] # it measures time, which the other tests would take from it
    chosen = [n for n in chosen if n not in alone] + alone
    def report(name, error):
        nonlocal bad
        print(("FAIL " if error else "ok   ") + name + (f"\n{error}" if error else ""), flush=True)
        bad += error is not None
    together = chosen[:len(chosen) - len(alone)]
    with concurrent.futures.ThreadPoolExecutor(os.cpu_count()) as pool:
        for name, error in zip(together, pool.map(one, together)): report(name, error)
    for name in alone: report(name, one(name))
    print(f"{len(chosen) - bad} passed, {bad} failed")
    sys.exit(bad > 0 or not chosen)

if __name__ == "__main__": main()
