<#
Installs B# on Windows, for the current user only:
  irm https://raw.githubusercontent.com/eduardoworrel/bsharp/main/install.ps1 | iex
B# comes with its C compiler, Clang with the libraries of MinGW-w64, so Visual Studio is not needed.

These variables change what it does:
  BSHARP_VERSION   a given version instead of the newest one
  BSHARP_INSTALL   the folder (default %LOCALAPPDATA%\Programs\bsharp)
  BSHARP_NO_PATH   leaves the PATH alone
#>
& {
    $ErrorActionPreference = 'Stop'
    $ProgressPreference = 'SilentlyContinue' # the progress bar makes downloads many times slower
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $repo = 'https://github.com/eduardoworrel/bsharp'
    $downloads = if ($env:BSHARP_DOWNLOADS) { $env:BSHARP_DOWNLOADS } else { "$repo/releases/download" }
    $install = if ($env:BSHARP_INSTALL) { $env:BSHARP_INSTALL } else { Join-Path $env:LOCALAPPDATA 'Programs\bsharp' }

    function Fetch($url, $file) { Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $file }
    function Verify($file, $want) {
        if ((Get-FileHash -Algorithm SHA256 $file).Hash -ne $want) { throw "$(Split-Path -Leaf $file) does not match its checksum; nothing was installed" }
    }
    # tar comes with Windows and unpacks many small files much faster than Expand-Archive.
    function Unpack($file, $folder) {
        New-Item -ItemType Directory -Force $folder | Out-Null
        & "$env:SystemRoot\System32\tar.exe" -xf $file -C $folder
        if ($LASTEXITCODE -ne 0) { throw "cannot unpack $file" }
    }

    if (-not [Environment]::Is64BitOperatingSystem) { throw 'B# needs a 64-bit Windows' }
    # On ARM, Windows runs the x64 programs.
    $version = $env:BSHARP_VERSION
    if (-not $version) {
        if ($env:BSHARP_DOWNLOADS) {
            # Through a file, since the server may not say that this is text.
            $file = New-TemporaryFile
            try { Fetch "$downloads/latest" $file; $version = "$(Get-Content $file)".Trim() } finally { Remove-Item $file }
        }
        else { $version = (Invoke-RestMethod 'https://api.github.com/repos/eduardoworrel/bsharp/releases/latest').tag_name }
    }
    $version = $version -replace '^v', ''
    if ($version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') { throw "``$version`` is not a version" }

    $toolchains = Join-Path $install 'toolchains'
    $target = Join-Path $toolchains $version
    $program = Join-Path $target 'bin\bsharp.exe'
    $work = Join-Path $toolchains ('.install-' + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Force $work | Out-Null
    try {
        if (Test-Path $program) { Write-Host "B# $version is already there." }
        else {
            $name = "bsharp-$version-windows-x64"
            Write-Host "Downloading B# $version..."
            Fetch "$downloads/v$version/SHA256SUMS" "$work\sums"
            Fetch "$downloads/v$version/$name.zip" "$work\$name.zip"
            $line = Get-Content "$work\sums" | Where-Object { ($_ -split '\s+\*?')[1] -eq "$name.zip" } | Select-Object -First 1
            if (-not $line) { throw "B# $version was not published for Windows" }
            Verify "$work\$name.zip" ($line -split '\s+')[0]
            Unpack "$work\$name.zip" "$work\bsharp"
            $env:BSHARP_TOOLCHAIN = 'local'
            try { $said = & "$work\bsharp\$name\bin\bsharp.exe" --version } finally { $env:BSHARP_TOOLCHAIN = $null }
            if ($said -ne "bsharp $version") { throw "the program does not start on this system: $said" }
            Move-Item "$work\bsharp\$name" $target
        }

        $llvm = '20261215'
        $clang = Join-Path $install 'llvm-mingw'
        $stamp = Join-Path $clang 'bsharp-release.txt'
        if (-not (Test-Path $stamp) -or (Get-Content $stamp) -ne $llvm) {
            $folder = "llvm-mingw-$llvm-ucrt-x86_64"
            Write-Host 'Downloading Clang and MinGW-w64 (190 MB)...'
            Fetch "https://github.com/mstorsjo/llvm-mingw/releases/download/$llvm/$folder.zip" "$work\clang.zip"
            Verify "$work\clang.zip" '3a8a99a53ba23f48e8f9c41214e3170a97aeb1b0b7d9dd2eb4e2c514669a2797'
            Unpack "$work\clang.zip" "$work\clang"
            Set-Content "$work\clang\$folder\bsharp-release.txt" $llvm
            if (Test-Path $clang) { Remove-Item -Recurse -Force $clang }
            Move-Item "$work\clang\$folder" $clang
        }
    }
    finally { Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue }

    $env:BSHARP_TOOLCHAIN = 'local'
    $before = $env:BSHARP_INSTALL; $env:BSHARP_INSTALL = $install
    try { & $program toolchain default $version | Out-Null; if ($LASTEXITCODE -ne 0) { throw 'cannot choose the default version' } }
    finally { $env:BSHARP_TOOLCHAIN = $null; $env:BSHARP_INSTALL = $before }
    Write-Host "Installed B# $version in $install."

    $bin = Join-Path $install 'bin'
    if (-not $env:BSHARP_NO_PATH) {
        # Read without expanding, so that entries such as %USERPROFILE%\bin stay as they are.
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
        $path = [string]$key.GetValue('Path', '', 'DoNotExpandEnvironmentNames')
        if (($path -split ';') -notcontains $bin) {
            $key.SetValue('Path', (@($path.TrimEnd(';'), $bin) | Where-Object { $_ }) -join ';', 'ExpandString')
            # Setting any variable through .NET tells open windows that the environment changed.
            [Environment]::SetEnvironmentVariable('BSHARP_PATH_CHANGED', $null, 'User')
            Write-Host "Added $bin to your PATH. Terminals opened from now on have it."
        }
        $key.Close()
        if (($env:Path -split ';') -notcontains $bin) { $env:Path = "$env:Path;$bin" }
    }
}
