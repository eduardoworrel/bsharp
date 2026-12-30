#!/usr/bin/env python3
"""Lets this Linux x64 machine test the package of another system: prints the path of a `bsharp` that runs it in an emulator.

  BSHARP=$(eng/foreign.py windows-x64) python3 eng/test.py programs errors library guide

windows-x64 runs in Wine, with the Clang that install.ps1 installs. linux-arm64 runs in qemu, and so do the programs it builds; it needs
qemu-user, gcc-aarch64-linux-gnu and libc6-dev-arm64-cross. What an emulator cannot do, such as an arm64 program that starts another, still needs the real machine."""
import hashlib, os, pathlib, re, shutil, subprocess, sys, urllib.request, zipfile
root = pathlib.Path(__file__).resolve().parent.parent
if sys.argv[1:] not in (["windows-x64"], ["linux-arm64"]): sys.exit(__doc__)
system = sys.argv[1]
version = re.search(r"<Version>(.*?)</Version>", (root / "src/compiler/BSharp.Compiler.csproj").read_text())[1]
package, work = root / "out" / f"bsharp-{version}-{system}", root / "out" / f"foreign-{system}"
if not package.is_dir(): sys.exit(f"build it first: eng/package.py {system}")
work.mkdir(parents=True, exist_ok=True)

def write(name, text):
    f = work / name
    f.write_text(text); f.chmod(0o755)
    return f

if system == "linux-arm64":
    absent = [t for t in ("qemu-aarch64", "aarch64-linux-gnu-gcc", "clang") if not shutil.which(t)]
    if absent: sys.exit("needs " + ", ".join(absent))
    # A finished program becomes a script that starts it in the emulator.
    cc = write("clang", f"""#!{sys.executable}
import os, subprocess, sys
a = sys.argv[1:]
link = "-c" not in a and "-o" in a
if link: i = a.index("-o") + 1; program = a[i]; a[i] += ".arm64"
r = subprocess.run(["{shutil.which('clang')}", "--target=aarch64-linux-gnu", *a]).returncode
if r == 0 and link:
    open(program, "w").write('#!/bin/sh\\nexec qemu-aarch64 -L /usr/aarch64-linux-gnu "$0.arm64" "$@"\\n'); os.chmod(program, 0o755)
sys.exit(r)
""")
    print(write("bsharp", f"""#!/bin/sh
export BSHARP_CC={cc} BSHARP_CACHE="${{BSHARP_CACHE:-{work}/cache}}"
exec qemu-aarch64 -L /usr/aarch64-linux-gnu {package}/bin/bsharp "$@"
"""))
else:
    if not shutil.which("wine"): sys.exit("needs wine")
    script = (root / "install.ps1").read_text()
    release, digest = re.search(r"\$llvm = '(\d+)'", script)[1], re.search(r"clang\.zip\" '([0-9a-f]{64})'", script)[1]
    if not (work / "llvm-mingw").is_dir():
        folder = f"llvm-mingw-{release}-ucrt-x86_64"
        file, _ = urllib.request.urlretrieve(f"https://github.com/mstorsjo/llvm-mingw/releases/download/{release}/{folder}.zip", work / "clang.zip")
        if hashlib.sha256(open(file, "rb").read()).hexdigest() != digest: sys.exit("Clang does not match its checksum")
        zipfile.ZipFile(file).extractall(work); os.remove(file)
        (work / folder).rename(work / "llvm-mingw")
    path = lambda p: "Z:" + str(p).replace("/", "\\\\")
    # Wine cannot start with a TMPDIR of Linux.
    print(write("bsharp", f"""#!/bin/sh
unset TMPDIR
export WINEDEBUG="${{WINEDEBUG:--all}}" BSHARP_INSTALL="${{BSHARP_INSTALL:-{path(work)}}}" BSHARP_CACHE="${{BSHARP_CACHE:-{path(work / 'cache')}}}"
exec wine {package}/bin/bsharp.exe "$@"
"""))
