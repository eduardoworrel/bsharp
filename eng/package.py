#!/usr/bin/env python3
"""Builds the compiler and packs it with the base library: out/bsharp-VERSION-SYSTEM-ARCH.tar.gz (.zip on Windows).
The archive holds one directory, and everything in it finds the rest by itself. Without arguments it builds for this machine.

  eng/package.py [SYSTEM-ARCH...]     such as linux-x64 linux-arm64 macos-arm64 windows-x64, or `all`

From Linux it builds for all four. Those of Linux need Zig when it is not for this machine, and use it whenever it is there (ZIG, or `zig`, or `pip install ziglang`),
since it links against an old C library, so that the compiler starts on old distributions. Those of Windows and macOS carry the .NET runtime inside one file,
because machine code for them can only be linked over there; the compiler is the same, and starts a little slower."""
import concurrent.futures as futures, os, pathlib, platform, re, shlex, shutil, subprocess, sys, tarfile, zipfile
root = pathlib.Path(__file__).resolve().parent.parent
out = root / "out"
version = re.search(r"<Version>(.*?)</Version>", (root / "src/compiler/BSharp.Compiler.csproj").read_text())[1]
here = ("windows" if os.name == "nt" else "macos" if sys.platform == "darwin" else "linux") + "-" + ("arm64" if platform.machine().lower() in ("arm64", "aarch64") else "x64")
known = ["linux-x64", "linux-arm64", "macos-arm64", "windows-x64"]

def zig():
    for c in [shlex.split(os.environ.get("ZIG", "")), ["zig"], [sys.executable, "-m", "ziglang"]]:
        if c and shutil.which(c[0]) and subprocess.run([*c, "version"], capture_output=True).returncode == 0: return c

def link(args):
    """Stands for the C compiler that .NET calls to link: the same options, without those Zig does not know."""
    skip = ("-Wl,--discard-all", "-Wl,--gc-sections", "-Wl,-pie", "-gz=zlib")
    args = [a for a in args if a not in skip and not a.startswith(("--target=", "-fuse-ld="))]
    return subprocess.run([*zig(), "cc", "-target", os.environ["BSHARP_LINK_TARGET"], *args]).returncode

def build(target):
    system, arch = target.split("-")
    name, exe = f"bsharp-{version}-{target}", ".exe" if system == "windows" else ""
    tree, work = out / name, out / f"build-{target}"
    for d in (tree, work): shutil.rmtree(d, ignore_errors=True)
    # Each build has its own copy of the sources: .NET keeps files beside them that are different for each system.
    shutil.copytree(root / "src", work / "src", ignore=shutil.ignore_patterns("bin", "obj"))
    native = work / "native"
    rid = {"linux": "linux", "macos": "osx", "windows": "win"}[system] + "-" + arch
    env, options = dict(os.environ), []
    if system == "linux" and here.startswith("linux") and (target != here or zig()):
        if not zig(): return f"{target}: needs Zig; install it with: pip install ziglang"
        script = work / "link"
        script.write_text(f"#!/bin/sh\nexec {shlex.quote(sys.executable)} {shlex.quote(str(root / 'eng/package.py'))} --link \"$@\"\n"); script.chmod(0o755)
        env["BSHARP_LINK_TARGET"] = {"x64": "x86_64", "arm64": "aarch64"}[arch] + "-linux-gnu.2.28"
        options = ["-p:PublishAot=true", "-p:StripSymbols=true", f"-p:CppCompilerAndLinker={script}"]
        if target != here: options.append(f"-p:ObjCopyName={shutil.which('llvm-objcopy') or {'x64': 'x86_64', 'arm64': 'aarch64'}[arch] + '-linux-gnu-objcopy'}")
    elif target == here: options = ["-p:PublishAot=true", "-p:StripSymbols=true"]
    else:
        options = ["--self-contained", "-p:PublishSingleFile=true", "-p:PublishTrimmed=true", "-p:PublishReadyToRun=true", "-p:IncludeNativeLibrariesForSelfExtract=true"]
        if system == "windows": options.append("-p:EnableCompressionInSingleFile=true")
    r = subprocess.run(["dotnet", "publish", str(work / "src/compiler"), "-c", "Release", "-r", rid, *options, "-o", str(native), "-v", "q", "-nologo"], cwd=work, env=env, capture_output=True, text=True)
    if r.returncode: return f"{target}: the build failed\n" + "\n".join(l for l in (r.stdout + r.stderr).splitlines() if "warning" not in l)

    (tree / "bin").mkdir(parents=True)
    shutil.copy2(native / f"BSharp.Compiler{exe}", tree / "bin" / f"bsharp{exe}")
    for part in ("lib", "runtime", "migrations"): shutil.copytree(root / part, tree / part)
    shutil.copy2(root / "LICENSE", tree)
    # What the package contains besides B# itself, with the terms of each.
    (tree / "licenses").mkdir()
    for file, to in {"src/roslyn/License.txt": "Roslyn.txt", "src/roslyn/THIRD-PARTY-NOTICES.txt": "Roslyn-third-party.txt", "runtime/vendor/mbedtls/LICENSE": "MbedTLS.txt",
                     "runtime/vendor/monocypher/LICENCE.md": "Monocypher.md", "runtime/fonts/OFL-Inter.txt": "Inter.txt", "runtime/fonts/OFL-JetBrainsMono.txt": "JetBrainsMono.txt"}.items():
        shutil.copy2(root / file, tree / "licenses" / to)
    # The .NET runtime is inside the program.
    packs = pathlib.Path(os.environ.get("NUGET_PACKAGES") or pathlib.Path.home() / ".nuget/packages")
    pack = max([p for id in (f"microsoft.netcore.app.runtime.nativeaot.{rid}", f"microsoft.netcore.app.runtime.{rid}") for p in (packs / id).glob("*/LICENSE.TXT")], key=lambda p: p.stat().st_mtime, default=None)
    if not pack: return f"{target}: cannot find the license of the .NET runtime in {packs}"
    shutil.copy2(pack, tree / "licenses/DotNet.txt"); shutil.copy2(pack.with_name("THIRD-PARTY-NOTICES.TXT"), tree / "licenses/DotNet-third-party.txt")
    shutil.rmtree(work)

    archive = out / (name + (".zip" if system == "windows" else ".tar.gz"))
    if system == "windows":
        with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as z:
            for f in sorted(tree.rglob("*")): z.write(f, f.relative_to(out))
    else:
        def plain(t): t.uid = t.gid = 0; t.uname = t.gname = ""; return t
        with tarfile.open(archive, "w:gz") as t: t.add(tree, name, filter=plain)
    print(archive.relative_to(root), f"{archive.stat().st_size / 1e6:.1f} MB", flush=True)

if __name__ == "__main__":
    if sys.argv[1:2] == ["--link"]: sys.exit(link(sys.argv[2:]))
    targets = sys.argv[1:] or [here]
    if targets == ["all"]: targets = known
    for t in targets:
        if t not in known and t != here: sys.exit(f"there is no package for `{t}`; there are {', '.join(known)}")
    # eng/release.py --no-build compares it with the commit it releases.
    commit = subprocess.run(["git", "describe", "--always", "--abbrev=40", "--dirty", "--exclude=*"], cwd=root, capture_output=True, text=True).stdout.strip()
    # Two at a time: each one keeps several processors and some gigabytes busy.
    with futures.ThreadPoolExecutor(2) as pool: problems = [p for p in pool.map(build, targets) if p]
    if problems: sys.exit("\n".join(problems))
    for t in targets: (out / f"bsharp-{version}-{t}.commit").write_text(commit)
