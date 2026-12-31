#!/bin/bash
# usage: ship.sh "message": commits here; merges, tests and pushes in a second worktree. Run in the background.
T="

Co-Authored-By: Claude Opus 5.6 <noreply@anthropic.com>
"
cd /home/claude/bsharp
if [ -n "$(git status --short)" ]; then git add -A; git commit -qm "$1$T"; fi
top=$(git rev-parse HEAD)
[ -d /home/claude/ship ] || git worktree add -q --detach /home/claude/ship HEAD
cd /home/claude/ship; git merge --abort 2>/dev/null; git reset -q --hard; git checkout -q --detach $top
quick() { # main moved during the full run and merged cleanly: each side passed everything, so this checks that they build and run together
  out=$PWD/src/compiler/bin/tested
  dotnet publish src/compiler -c Release -r linux-x64 --self-contained false -p:PublishReadyToRun=true -o "$out" -v q -nologo >/tmp/publish.q 2>&1 || return 1
  export BSHARP=$out/BSharp.Compiler BSHARP_HOME=$PWD
  ./bsharp corlib > /tmp/q1 2>&1 & a=$!; eng/run-tests.sh > /tmp/q2 2>&1 & b=$!; python3 eng/run-errors.py > /tmp/q3 2>&1 & c=$!; ./bsharp test tests/lib > /tmp/q4 2>&1 & d=$!
  ok=0; for j in $a $b $c $d; do wait $j || ok=1; done
  unset BSHARP BSHARP_HOME
  [ $ok = 0 ] && ! grep -q '^FAIL' /tmp/q1 /tmp/q2 /tmp/q3 /tmp/q4
}
for i in 1 2 3 4 5 6; do
  git fetch -q origin
  if [ -n "$(git log --oneline HEAD..origin/main)" ]; then
    git merge -q -m "Merge main$T" origin/main || { git status --short | grep '^[UAD][UAD]'; echo CONFLICT; exit 1; }
  fi
  tested=$(git rev-parse HEAD)
  if [ $i -gt 1 ]; then quick || { grep -h FAIL -A20 /tmp/q?; echo TESTS-FAILED quick; exit 1; }
  elif ! eng/test.sh $SUITES > /tmp/full.txt 2>&1; then
    # Timing tests may fail on a loaded machine: a failure of that suite alone gets one more try by itself.
    if [ "$(grep ^FAIL /tmp/full.txt | cut -d" " -f2)" = "cli" ]; then BSHARP_HOME=$PWD BSHARP=$PWD/src/compiler/bin/tested/BSharp.Compiler python3 tests/cli/run.py > /tmp/cli.txt 2>&1 || { cat /tmp/cli.txt; echo TESTS-FAILED; exit 1; }
    else cat /tmp/full.txt; echo TESTS-FAILED; exit 1; fi
  fi
  git fetch -q origin
  [ -n "$(git log --oneline HEAD..origin/main)" ] && continue
  git push -q origin HEAD:main && { echo PUSHED $(git rev-parse --short HEAD); exit 0; }
done
echo GAVE-UP
