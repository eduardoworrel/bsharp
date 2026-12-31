# Releasing a version

One Linux x64 machine prepares everything:

```sh
pip install ziglang                 # links the Linux packages against an old C library
eng/release.py                      # about half an hour; writes out/release/vVERSION
eng/release.py --publish            # sends exactly those files to GitHub
```

Change `<Version>` in `src/compiler/BSharp.Compiler.csproj`, write the notes in `docs/releases/VERSION.md`, and commit first. `eng/release.py` builds the four packages and the VS Code extension, installs the Linux package with `install.sh`, runs every suite with it, and runs the Windows package in Wine and the arm64 package in qemu. It publishes nothing without `--publish`, which needs [gh](https://cli.github.com) signed in on your own machine: Claude's cloud sessions may not create releases. Copy `out/release` there when the version was prepared elsewhere.

`eng/test.py --require` names the tools that are missing. The package lists of Ubuntu are in `.github/workflows/ci.yml`.

After the first version is out, change the line in `README.md` that says that none was published.

## What an emulator does not show

Two things need the real system before a version that promises them. Copy `out/release` there, together with a clone of this repository at the same commit.

### A Mac with Apple silicon

Nothing in the macOS package has run when it leaves Linux. It needs the command line tools of Xcode (`xcode-select --install`).

```sh
(cd out/release && python3 -m http.server 8000) &
BSHARP_DOWNLOADS=http://localhost:8000 BSHARP_INSTALL=$PWD/out/installed sh install.sh --version 0.1.0 --no-path
BSHARP=$PWD/out/installed/bin/bsharp python3 eng/test.py | tee mac.txt
kill %1
```

`eng/test.py` skips what a Mac cannot run, and says why. Do not expect `window-macos` to be skipped: it opens a window for a moment.

### Windows on x64

Wine stands in for Windows in the suites `programs`, `errors`, `library`, `guide`, `testing` and `corlib`. These parts still need Windows: `install.ps1` with its change of `PATH` and its download of Clang, `bsharp update` and `bsharp toolchain`, packages from Git, and .NET libraries. In PowerShell, with Python, Git and the .NET 10 SDK installed:

```powershell
$site = Start-Process python '-m http.server 8000 -d out/release' -PassThru -NoNewWindow
$env:BSHARP_DOWNLOADS = 'http://localhost:8000'; $env:BSHARP_VERSION = '0.1.0'
.\install.ps1; Remove-Item Env:BSHARP_DOWNLOADS
$env:BSHARP = "$env:LOCALAPPDATA\Programs\bsharp\bin\bsharp.exe"
python eng/test.py cli errors programs library guide testing corlib dotnet dotnet-library | Tee-Object windows.txt
Stop-Process $site.Id
```
