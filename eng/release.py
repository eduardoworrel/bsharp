#!/usr/bin/env python3
"""Prepares a version on one Linux x64 machine: builds the four packages and the VS Code extension, installs and tests them, and writes
out/release/vVERSION with their checksums. The version is <Version> in src/compiler/BSharp.Compiler.csproj.

  eng/release.py              build, test and lay out the files
  eng/release.py --no-build   use the packages already in out/
  eng/release.py --publish    create the tag and the release on GitHub from what was laid out; needs gh, signed in

--publish refuses files that were not tested, and tags the commit they come from, which must be in main."""
import argparse, hashlib, http.server, json, os, pathlib, re, shutil, subprocess, sys, tempfile, threading
root = pathlib.Path(__file__).resolve().parent.parent
os.chdir(root)
a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
a.add_argument("--no-build", action="store_true"); a.add_argument("--publish", action="store_true")
a = a.parse_args()
repository = "eduardoworrel/bsharp"
version = re.search(r"<Version>(.*?)</Version>", (root / "src/compiler/BSharp.Compiler.csproj").read_text())[1]
place = root / "out/release" / f"v{version}"
notes = root / f"docs/releases/{version}.md"
files = [f"bsharp-{version}-{s}" for s in ("linux-x64.tar.gz", "linux-arm64.tar.gz", "macos-arm64.tar.gz", "windows-x64.zip")] + ["bsharp.vsix"]
inside = ["src", "lib", "runtime", "migrations", "eng/package.py", "editors/vscode", "LICENSE"] # what ends up in those files
record = place.parent / f"v{version}.json"

def run(*args, **more):
    print("+", *args, flush=True)
    if subprocess.run(args, **more).returncode: sys.exit(f"failed: {' '.join(map(str, args))}")
def output(*args): return subprocess.run(args, check=True, capture_output=True, text=True).stdout.strip()
def digest(f): return hashlib.sha256(f.read_bytes()).hexdigest()
def clean():
    if output("git", "status", "--porcelain"): sys.exit("commit your changes first: a version is made from a commit")
    return output("git", "rev-parse", "HEAD")

def publish():
    if not record.exists(): sys.exit("prepare it first: eng/release.py")
    ready = json.loads(record.read_text())
    commit = ready["commit"]
    output("git", "fetch", "-q", "origin", "main")
    if subprocess.run(["git", "merge-base", "--is-ancestor", commit, "origin/main"]).returncode: sys.exit(f"the files come from {commit[:10]}, which is not in main")
    for name, want in ready["files"].items():
        if digest(place / name) != want: sys.exit(f"{name} changed after it was tested")
    def api(*args): return json.loads(output("gh", "api", *args))
    # A draft shows nothing until every file is there.
    release = api(f"repos/{repository}/releases", "-f", f"tag_name=v{version}", "-f", f"target_commitish={commit}", "-f", f"name=B# {version}",
                  "-F", "draft=true", "-F", f"prerelease={'true' if '-' in version else 'false'}", "-F", f"body=@{notes}")
    for name in ready["files"]:
        api("-X", "POST", f"https://uploads.github.com/repos/{repository}/releases/{release['id']}/assets?name={name}", "-H", "Content-Type: application/octet-stream", "--input", str(place / name))
        print("sent", name, flush=True)
    print(api("-X", "PATCH", f"repos/{repository}/releases/{release['id']}", "-F", "draft=false")["html_url"])

def install(folder):
    """Installs from a local server, the way a person does from GitHub. Returns the installed command."""
    class Quiet(http.server.SimpleHTTPRequestHandler):
        def __init__(self, *args): super().__init__(*args, directory=str(place.parent))
        def log_message(self, *args): pass
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Quiet)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    env = dict(os.environ, BSHARP_DOWNLOADS=f"http://127.0.0.1:{server.server_port}", BSHARP_INSTALL=str(folder), NO_PROXY="127.0.0.1", no_proxy="127.0.0.1")
    run("sh", "install.sh", "--version", version, "--no-path", env=env)
    server.shutdown()
    return folder / "bin/bsharp"

if a.publish: publish(); sys.exit()
commit = clean()
if not notes.exists(): sys.exit(f"write what is in this version in {notes.relative_to(root)}")
record.unlink(missing_ok=True)
if not a.no_build:
    run(sys.executable, "eng/package.py", "all")
    editor = root / "editors/vscode"
    run("npm", "ci", "--no-audit", "--no-fund", cwd=editor)
    run("npm", "run", "build", cwd=editor)
    run("npx", "--yes", "@vscode/vsce", "package", "--no-dependencies", "--out", str(root / "out/bsharp.vsix"), cwd=editor)
for f in files[:4]:
    built = root / "out" / (re.sub(r"\.(tar\.gz|zip)$", "", f) + ".commit")
    made = built.read_text() if built.exists() else "nothing known"
    if "-dirty" in made or subprocess.run(["git", "diff", "--quiet", made, commit, "--", *inside], capture_output=True).returncode: sys.exit(f"{f} was built from {made[:16]}, which differs from the current commit; build it again")
shutil.rmtree(place, ignore_errors=True)
place.mkdir(parents=True)
for f in files: shutil.copy2(root / "out" / f, place)
(place / "SHA256SUMS").write_text("".join(f"{digest(place / f)}  {f}\n" for f in files))
with tempfile.TemporaryDirectory() as d:
    command = install(pathlib.Path(d) / "bsharp")
    run(sys.executable, "eng/test.py", "--require", env=dict(os.environ, BSHARP=str(command)))
# One at a time, since the emulators are slow and some tests have a time limit.
for system in ("windows-x64", "linux-arm64"): run(sys.executable, "eng/test.py", "--require", "--system", system)
if clean() != commit: sys.exit("the commit changed meanwhile")
record.write_text(json.dumps({"commit": commit, "files": {f: digest(place / f) for f in [*files, "SHA256SUMS"]}}, indent=1))
print(f"B# {version} is ready in {place.relative_to(root)}. Nothing was published. macos-arm64 was built, but no Mac ran it.")
