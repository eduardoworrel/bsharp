#!/usr/bin/env python3
"""Builds the demos as static files, for any web server: demos/build.py [-o out/demos] [board] [particles]
Needs what `bsharp build --web` needs. Particles also needs the .NET 10 SDK with `dotnet workload install wasm-tools`."""
import argparse, gzip, os, pathlib, shutil, subprocess, tempfile

here = pathlib.Path(__file__).resolve().parent
bsharp = os.environ.get("BSHARP") or str(here.parent / "bsharp")
a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
a.add_argument("demos", nargs="*", help="board, particles; both when none is named")
a.add_argument("-o", "--output", type=pathlib.Path, default=here.parent / "out" / "demos")
a = a.parse_args()
demos = a.demos or ["board", "particles"]
if unknown := set(demos) - {"board", "particles"}: a.error(f"there is no demo {', '.join(unknown)}")


def web(files, to):
    subprocess.run([bsharp, "build", *map(str, files), "--web", "--release", "-o", str(to)], check=True)


def size(name, folder):
    files = [f for f in folder.rglob("*") if f.is_file()]
    print(f"{name}: {sum(f.stat().st_size for f in files) / 1e3:,.0f} KB, {sum(len(gzip.compress(f.read_bytes(), 9)) for f in files) / 1e3:,.0f} KB with gzip")


def board(to):
    to.mkdir(parents=True)
    for f in ("index.html", "page.css", "terminal.png", "window.png"): shutil.copy(here / "board" / f, to)
    # Some servers refuse names that they do not know.
    shutil.copy(here / "board" / "board.bs", to / "board.bs.txt")
    web([here / "board" / "board.bs"], to)
    (to / "module.js").unlink()
    with tempfile.TemporaryDirectory() as t:
        for f in ("app.wasm", "app.js", "wasi.js"): shutil.copy(to / f, t)
        size("board, B#", pathlib.Path(t))


def particles(to):
    source = here / "particles"
    shutil.copytree(source / "page", to)
    with tempfile.TemporaryDirectory() as t:
        t = pathlib.Path(t)
        web([source / "bsharp" / "particles.bs", source / "bsharp" / "world.bs"], t / "b")
        (to / "bsharp").mkdir()
        for f in ("app.wasm", "module.js", "wasi.js"): shutil.copy(t / "b" / f, to / "bsharp")
        r = subprocess.run(["dotnet", "publish", str(source / "csharp"), "-c", "Release", "-o", str(t / "c"), "-v", "q", "--nologo"], capture_output=True, text=True)
        if r.returncode: raise SystemExit(r.stdout + r.stderr)
        # The server decides how to compress; the page counts what arrives.
        shutil.copytree(t / "c" / "wwwroot" / "_framework", to / "csharp" / "_framework", ignore=shutil.ignore_patterns("*.gz", "*.br"))
    size("particles, B#", to / "bsharp")
    size("particles, C#", to / "csharp")


for name in demos:
    to = a.output / name
    if to.exists(): shutil.rmtree(to)
    {"board": board, "particles": particles}[name](to)
    print(to)
