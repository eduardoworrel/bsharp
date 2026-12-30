"""Installed versions: update, choosing a version per project, checksums. A small server stands for GitHub."""
import contextlib, hashlib, http.server, io, json, os, pathlib, platform, shutil, sys, tarfile, threading, zipfile
from run import BSHARP, ROOT, has, lacks

WINDOWS = os.name == "nt"
SYSTEM = "windows" if WINDOWS else "macos" if sys.platform == "darwin" else "linux"
ARCH = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
EXE = "bsharp.exe" if WINDOWS else "bsharp"
VERSION = "0.1.0"

def real_program():
    """The compiler under test as a file that can be copied, with the files it needs beside it."""
    p = pathlib.Path(BSHARP)
    if p == ROOT / "bsharp": p = ROOT / "src/compiler/bin/Release/net10.0" / ("BSharp.Compiler.exe" if WINDOWS else "BSharp.Compiler")
    return p

def lay_out(folder):
    """An installed version made of the compiler under test."""
    program = real_program()
    if program.stem == "bsharp": (folder / "bin").mkdir(parents=True); shutil.copy2(program, folder / "bin" / EXE)
    else:
        shutil.copytree(program.parent, folder / "bin")
        (folder / "bin" / program.name).rename(folder / "bin" / EXE)
    home = next((d for d in program.resolve().parents if (d / "lib/System").is_dir()), ROOT)
    for part in ("lib", "runtime"):
        if WINDOWS: shutil.copytree(home / part, folder / part)
        else: (folder / part).symlink_to(home / part)

@contextlib.contextmanager
def github(b, versions, spoil=False, latest=None):
    """Serves the given versions; each is a program that says its version and its arguments."""
    files, releases = {}, {}
    for v in versions:
        name = f"bsharp-{v}-{SYSTEM}-{ARCH}"
        script = f'#!/bin/sh\nif [ "$1" = --version ]; then echo "bsharp {v}"; else echo "version {v} ran: $*"; exit 7; fi\n'.encode()
        data = io.BytesIO()
        with tarfile.open(fileobj=data, mode="w:gz") as t:
            i = tarfile.TarInfo(f"{name}/bin/bsharp"); i.size = len(script); i.mode = 0o755
            t.addfile(i, io.BytesIO(script))
        files[f"/{v}/{name}.tar.gz"] = data.getvalue()
        files[f"/{v}/SHA256SUMS"] = f"{'0' * 64 if spoil else hashlib.sha256(data.getvalue()).hexdigest()}  {name}.tar.gz\n".encode()
        releases[v] = [p for p in files if p.startswith(f"/{v}/")]
    class Handler(http.server.BaseHTTPRequestHandler):
        def do_GET(self):
            base = f"http://127.0.0.1:{self.server.server_port}"
            prefix = "/repos/eduardoworrel/bsharp/releases/"
            body = files.get(self.path)
            if self.path.startswith(prefix):
                v = (latest or versions[-1]) if self.path == prefix + "latest" else self.path[len(prefix + "tags/v"):]
                if v in releases: body = json.dumps({"tag_name": f"v{v}", "html_url": f"https://example.com/v{v}", "assets": [{"name": p.split("/")[-1], "url": base + p} for p in releases[v]]}).encode()
            self.send_response(200 if body else 404); self.send_header("Content-Length", str(len(body or b""))); self.end_headers(); self.wfile.write(body or b"")
        def log_message(self, *a): pass
    s = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=s.serve_forever, daemon=True).start()
    home = b.path / "home" / ".bsharp"
    lay_out(home / "toolchains" / VERSION)
    b.env.update(BSHARP_INSTALL=str(home), BSHARP_GITHUB_API=f"http://127.0.0.1:{s.server_port}")
    b.env.pop("BSHARP_TOOLCHAIN"); b.env.pop("BSHARP_HOME", None)
    b.command = str(home / "bin" / EXE)
    try:
        b.exec([str(home / "toolchains" / VERSION / "bin" / EXE), "toolchain", "default", VERSION])
        yield home
    finally: s.shutdown(); s.server_close()

if not WINDOWS: # the published programs are shell scripts here
    def test_update_installs_the_newest_version(b):
        with github(b, ["0.1.1", "0.2.0"]) as home:
            has(b.exec([b.command, "--version"]), "bsharp 0.1.0")
            has(b.exec([b.command, "update", "--check"], code=1), "B# 0.2.0 is available; you have 0.1.0")
            has(b.exec([b.command, "update"]), "updated B# from 0.1.0 to 0.2.0", "https://example.com/v0.2.0")
            has(b.exec([b.command, "check", "x"], code=7), "version 0.2.0 ran: check x")
            has(b.exec([str(home / "toolchains/0.1.0/bin/bsharp"), "toolchain", "list"]), "0.1.0\n0.2.0  (default)")
            has(b.exec([str(home / "toolchains/0.1.0/bin/bsharp"), "update"]), "0.2.0 is the newest version")

    def test_update_refuses_a_download_that_changed(b):
        with github(b, ["0.2.0"], spoil=True) as home:
            has(b.exec([b.command, "update"], code=1), "does not match its checksum; nothing was installed")
            assert [d.name for d in (home / "toolchains").iterdir()] == [VERSION]
            has(b.exec([b.command, "--version"]), "bsharp 0.1.0")

    def test_a_project_chooses_its_version(b):
        with github(b, ["0.2.0", "0.3.0"]) as home:
            # Keys that this version does not know must not stop it from starting the right one.
            b.write("app/bsharp.toml", '[package]\nname = "app"\ntoolchain = "0.2.0"\nfuture = 1\n')
            b.write("app/src/deep/M.bs", "")
            has(b.exec([b.command, "check", "--release"], cwd="app/src/deep", code=7), "B# 0.2.0, which is not installed", "version 0.2.0 ran: check --release")
            lacks(b.exec([b.command, "check"], cwd="app", code=7), "not installed")
            has(b.exec([b.command, "--version"]), "bsharp 0.1.0")
            has(b.exec([b.command, "--version"], env={"BSHARP_TOOLCHAIN": "0.3.0"}), "bsharp 0.3.0")
            has(b.exec([b.command, "check"], cwd="app", env={"BSHARP_TOOLCHAIN": "local"}, code=2), "unknown key `future`")
            has(b.exec([b.command, "toolchain", "remove", "0.2.0"]), "removed")
            has(b.exec([b.command, "toolchain", "remove", "0.1.0"], code=2), "is the default")

    def test_a_newer_default_does_not_move_projects(b):
        with github(b, ["0.2.0"]):
            b.exec([b.command, "new", "app"])
            has(b.exec([b.command, "update"], cwd="app"), "this project still uses 0.1.0", "bsharp rewrite --to 0.2.0")
            has(b.read("app/bsharp.toml"), 'toolchain = "0.1.0"')

    def release(b, version=VERSION):
        """A folder laid out like the downloads of a release, with the compiler under test."""
        name = f"bsharp-{version}-{SYSTEM}-{ARCH}"
        lay_out(b.path / "made" / name)
        folder = b.path / "downloads" / f"v{version}"
        folder.mkdir(parents=True)
        with tarfile.open(folder / f"{name}.tar.gz", "w:gz") as t: t.add(b.path / "made" / name / "bin", f"{name}/bin")
        digest = hashlib.sha256((folder / f"{name}.tar.gz").read_bytes()).hexdigest()
        (folder / "SHA256SUMS").write_text(f"{'1' * 64}  other.tar.gz\n{digest}  {name}.tar.gz\n")
        (b.path / "downloads" / "latest").write_text(version + "\n")
        (b.path / "person").mkdir()
        b.env.update(HOME=str(b.path / "person"), SHELL="/bin/zsh", BSHARP_DOWNLOADS=(b.path / "downloads").as_uri())
        for v in ("BSHARP_TOOLCHAIN", "BSHARP_HOME", "BSHARP_INSTALL", "ZDOTDIR"): b.env.pop(v, None)
        return folder / "SHA256SUMS"

    def test_install_script(b):
        release(b)
        has(b.exec(["sh", str(ROOT / "install.sh")]), "Installed B# 0.1.0", "to your PATH in")
        has(b.exec([str(b.path / "person/.bsharp/bin/bsharp"), "--version"]), "bsharp 0.1.0")
        has(b.exec(["zsh" if shutil.which("zsh") else "sh", "-c", ". ~/.zshrc; bsharp toolchain list"]), "0.1.0  (default)")
        has(b.exec(["sh", str(ROOT / "install.sh")]), "already there")
        assert b.read("person/.zshrc").count("PATH") == 2, b.read("person/.zshrc") # one line, which names it twice
        assert not [d for d in (b.path / "person/.bsharp/toolchains").iterdir() if d.name.startswith(".")]

    def test_install_script_refuses(b):
        sums = release(b)
        has(b.exec(["sh", str(ROOT / "install.sh"), "--version", "9.9.9"], code=1), "B# 9.9.9 was not published")
        has(b.exec(["sh", str(ROOT / "install.sh"), "--version", "../x"], code=1), "is not a version")
        sums.write_text(sums.read_text().replace("\n", "0\n").replace("  ", "0  "))
        has(b.exec(["sh", str(ROOT / "install.sh"), "--version", VERSION], code=1), "nothing was installed")
        assert not (b.path / "person/.bsharp/bin").exists() and not (b.path / "person/.zshrc").exists()

def test_toolchain_use_writes_the_manifest(b):
    b.bsharp("new", "app")
    has(b.bsharp("toolchain", "use", "0.4.0", cwd="app"), "bsharp.toml now asks for B# 0.4.0")
    has(b.read("app/bsharp.toml"), 'toolchain = "0.4.0"')
    has(b.bsharp("toolchain", "use", "four", cwd="app", code=2), "is not a version")
    has(b.bsharp("toolchain", "instal", "0.4.0", code=2), "did you mean `install`")
