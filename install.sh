#!/bin/sh
# Installs B# on Linux and macOS, for the current user only:
#   curl -fsSL https://raw.githubusercontent.com/eduardoworrel/bsharp/main/install.sh | sh
# Options, after `| sh -s --`:
#   --version X.Y.Z    a given version instead of the newest one
#   --no-path          leave the shell's start-up files alone
# BSHARP_INSTALL changes the folder (default ~/.bsharp).
set -eu

main() {
  repo=https://github.com/eduardoworrel/bsharp
  downloads=${BSHARP_DOWNLOADS:-$repo/releases/download}
  home=${BSHARP_INSTALL:-$HOME/.bsharp}
  version= path=yes
  while [ $# -gt 0 ]; do
    case $1 in
      --version) [ $# -gt 1 ] || fail "--version needs a value"; version=${2#v}; shift ;;
      --no-path) path=no ;;
      *) fail "unknown option $1" ;;
    esac
    shift
  done

  case $(uname -s) in Linux) system=linux ;; Darwin) system=macos ;; *) fail "there is no B# for $(uname -s); on Windows, use install.ps1" ;; esac
  case $(uname -m) in x86_64 | amd64) arch=x64 ;; aarch64 | arm64) arch=arm64 ;; *) fail "there is no B# for $(uname -m) processors" ;; esac
  # A terminal under Rosetta says x86_64 on Apple Silicon.
  if [ $system = macos ] && [ $arch = x64 ]; then
    [ "$(sysctl -n sysctl.proc_translated 2>/dev/null || echo 0)" = 1 ] || fail "on macOS, B# needs Apple Silicon"
    arch=arm64
  fi
  if [ $system = linux ] && ls /lib/ld-musl-* >/dev/null 2>&1; then fail "B# needs a Linux with glibc; this one uses musl"; fi

  if [ -z "$version" ]; then
    # The page of the newest release redirects to its tag, with no limit on requests.
    version=$(newest) || fail "cannot find the newest version"
  fi
  case $version in *[!0-9A-Za-z.-]* | "" | .* | -*) fail "\`$version\` is not a version" ;; esac

  name=bsharp-$version-$system-$arch
  target=$home/toolchains/$version
  if [ -x "$target/bin/bsharp" ]; then
    echo "B# $version is already there."
  else
    mkdir -p "$home/toolchains"
    work=$(mktemp -d "$home/toolchains/.install.XXXXXX")
    trap 'rm -rf "$work"' EXIT
    trap 'exit 130' INT TERM HUP
    echo "Downloading B# $version for $system-$arch..."
    fetch "$downloads/v$version/SHA256SUMS" "$work/sums" || fail "B# $version was not published"
    fetch "$downloads/v$version/$name.tar.gz" "$work/$name.tar.gz" || fail "B# $version was not published for $system-$arch"
    want=$(awk -v f="$name.tar.gz" '$2 == f || $2 == "*" f { print $1 }' "$work/sums")
    if command -v sha256sum >/dev/null; then have=$(sha256sum <"$work/$name.tar.gz"); else have=$(shasum -a 256 <"$work/$name.tar.gz"); fi
    [ -n "$want" ] && [ "$want" = "${have%% *}" ] || fail "the download does not match its checksum; nothing was installed"
    tar -xzf "$work/$name.tar.gz" -C "$work"
    said=$(BSHARP_TOOLCHAIN=local "$work/$name/bin/bsharp" --version) || fail "the program does not start on this system"
    [ "$said" = "bsharp $version" ] || fail "the download says it is \`$said\`"
    mv "$work/$name" "$target"
  fi
  BSHARP_INSTALL=$home BSHARP_TOOLCHAIN=local "$target/bin/bsharp" toolchain default "$version" >/dev/null
  echo "Installed B# $version in $home."

  case ":$PATH:" in
    *":$home/bin:"*) ;;
    *) if [ $path = yes ]; then add_path; else echo "Add $home/bin to your PATH."; fi ;;
  esac
  if ! command -v clang >/dev/null || ! clang --version >/dev/null 2>&1; then
    echo
    echo "B# builds programs with Clang 16 or newer, which is missing. To install it:"
    if [ $system = macos ]; then echo "  xcode-select --install"
    elif command -v apt-get >/dev/null; then echo "  sudo apt-get install clang lld"
    elif command -v dnf >/dev/null; then echo "  sudo dnf install clang lld"
    elif command -v pacman >/dev/null; then echo "  sudo pacman -S clang lld"
    elif command -v zypper >/dev/null; then echo "  sudo zypper install clang lld"
    else echo "  use your system's package manager; the packages are usually called clang and lld"; fi
  fi
}

fail() { echo "error: $*" >&2; exit 1; }

fetch() {
  if command -v curl >/dev/null; then curl -fsSL --retry 3 -o "$2" "$1"
  elif command -v wget >/dev/null; then wget -q -O "$2" "$1"
  else fail "curl or wget is needed"; fi
}

newest() {
  if [ -n "${BSHARP_DOWNLOADS:-}" ]; then fetch "$BSHARP_DOWNLOADS/latest" -; return; fi
  if command -v curl >/dev/null; then url=$(curl -fsSLI -o /dev/null -w '%{url_effective}' "$repo/releases/latest")
  else url=$(wget -S --spider "$repo/releases/latest" 2>&1 | awk '/^ *Location: /{ u = $2 } END { print u }'); fi
  case $url in */tag/v*) echo "${url##*/tag/v}" ;; *) return 1 ;; esac
}

add_path() {
  # The folder is written literally only when it is not the usual one.
  shown=$home; [ "$home" != "$HOME/.bsharp" ] || shown='$HOME/.bsharp'
  case ${SHELL##*/} in
    zsh) file=${ZDOTDIR:-$HOME}/.zshrc line="export PATH=\"$shown/bin:\$PATH\"" ;;
    fish) file=${XDG_CONFIG_HOME:-$HOME/.config}/fish/conf.d/bsharp.fish line="fish_add_path \"$shown/bin\"" ;;
    bash) file=$HOME/.bashrc; [ $system = linux ] || file=$HOME/.bash_profile; line="export PATH=\"$shown/bin:\$PATH\"" ;;
    *) file=$HOME/.profile line="export PATH=\"$shown/bin:\$PATH\"" ;;
  esac
  if ! grep -qsF "$line" "$file"; then
    mkdir -p "$(dirname "$file")"
    printf '\n# B#\n%s\n' "$line" >>"$file"
  fi
  echo "Added $home/bin to your PATH in $file. Open a new terminal, or run:"
  echo "  export PATH=\"$home/bin:\$PATH\""
}

# In a function, so that a download cut in the middle runs nothing.
main "$@"
