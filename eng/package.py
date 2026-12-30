#!/usr/bin/env python3
"""Builds the compiler to machine code and packs it with the base library: out/bsharp-VERSION-SYSTEM-ARCH.tar.gz (.zip on Windows).
It builds for the machine it runs on. The archive holds one directory, and everything in it finds the rest by itself."""
import os, pathlib, platform, re, shutil, subprocess, sys, tarfile, zipfile
root = pathlib.Path(__file__).resolve().parent.parent
windows, mac = os.name == "nt", sys.platform == "darwin"
system = "windows" if windows else "macos" if mac else "linux"
arch = "arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64"
version = re.search(r"<Version>(.*?)</Version>", (root / "src/compiler/BSharp.Compiler.csproj").read_text())[1]
name = f"bsharp-{version}-{system}-{arch}"
out = root / "out"
tree, native = out / name, out / "native"
exe = ".exe" if windows else ""

for d in (tree, native): shutil.rmtree(d, ignore_errors=True)
rid = f"{'win' if windows else 'osx' if mac else 'linux'}-{arch}"
r = subprocess.run(["dotnet", "publish", "src/compiler", "-c", "Release", "-r", rid, "-p:PublishAot=true", "-p:StripSymbols=true", "-o", str(native), "-v", "q", "-nologo"], cwd=root, capture_output=True, text=True)
if r.returncode: sys.exit("\n".join(l for l in (r.stdout + r.stderr).splitlines() if "warning" not in l))

(tree / "bin").mkdir(parents=True)
shutil.copy2(native / f"BSharp.Compiler{exe}", tree / "bin" / f"bsharp{exe}")
for part in ("lib", "runtime", "migrations"): shutil.copytree(root / part, tree / part)
shutil.copy2(root / "LICENSE", tree)
# What the package contains besides B# itself, with the terms of each.
(tree / "licenses").mkdir()
for file, to in {"src/roslyn/License.txt": "Roslyn.txt", "src/roslyn/THIRD-PARTY-NOTICES.txt": "Roslyn-third-party.txt", "runtime/vendor/mbedtls/LICENSE": "MbedTLS.txt",
                 "runtime/vendor/monocypher/LICENCE.md": "Monocypher.md", "runtime/fonts/OFL-Inter.txt": "Inter.txt", "runtime/fonts/OFL-JetBrainsMono.txt": "JetBrainsMono.txt"}.items():
    shutil.copy2(root / file, tree / "licenses" / to)
shutil.rmtree(native)

archive = out / (name + (".zip" if windows else ".tar.gz"))
if windows:
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
        for f in sorted(tree.rglob("*")): z.write(f, f.relative_to(out))
else:
    def plain(t): t.uid = t.gid = 0; t.uname = t.gname = ""; return t
    with tarfile.open(archive, "w:gz") as t: t.add(tree, name, filter=plain)
print(archive.relative_to(root), f"{archive.stat().st_size / 1e6:.1f} MB")
