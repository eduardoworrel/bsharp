#!/usr/bin/env bash
# Takes the pictures of the page, terminal.png and window.png, on a virtual screen. Needs xvfb, xterm, xdotool and imagemagick.
set -e
cd "$(dirname "$0")"
dir=$(mktemp -d); trap 'kill $(jobs -p) 2>/dev/null; rm -rf "$dir"' EXIT
../../bsharp build board.bs --release -o "$dir/board"
export DISPLAY=:77 LANG=C.UTF-8 COLORTERM=truecolor
Xvfb :77 -screen 0 2200x1500x24 -nolisten tcp >/dev/null 2>&1 &
sleep 1
xterm -u8 -tn xterm-256color -fa 'DejaVu Sans Mono' -fs 11 -geometry 104x33+0+0 -b 0 -bw 0 -bg '#16181c' -fg '#e8eaed' -T terminal -e "$dir/board" &
sleep 2
import -window "$(xdotool search --name '^terminal|^Board' | head -1)" -strip -depth 8 terminal.png
kill $!
"$dir/board" --window < /dev/null &
sleep 2
import -window "$(xdotool search --name '^Board' | tail -1)" -strip -depth 8 window.png
kill $!
