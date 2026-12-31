# Compiler thread: tools that were only on its machine

- `ship.sh "message"`: commits the main tree, merges main in a second worktree, runs `eng/test.sh` (or only `SUITES="..."`) and pushes to main if all pass. Paths (`/home/claude/bsharp`, `/home/claude/ship`) and the commit trailer are fixed in it: change them.
- `cmp.sh "command args" ...`: best of 7 runs, in ms.
- `attack/`: small programs that try to break the ownership and null checks. `bash run.sh 's*'` builds each with sanitizers and prints the diagnostic or the output (paths fixed in it). `old` and `old3` are earlier rounds. The cases that found a bug are already in `tests/errors` and `tests/run`.
- `perf/`: the JSON benchmark split in phases, in B# and in Blood. Arguments: count, then 0 = only create, 1 = also write, 2 = also read, 3 (B# only) = read twice.

How Blood was installed for comparison: clone https://github.com/anomalyco/blood, then `sh tools/install/install.sh --version 0.0.28 --root DIR`.
- `perf/` also has the words benchmark in phases (`wphase`: 0 = only the text, 1 = also split it, 2 = also count), calls through interfaces (`interfaces.bs`), and two programs that print or check many numbers, to compare the output of two versions of the runtime (`digits.bs`, `doubles.bs`).
- `auditcheck.py`: runs `bsharp check` on the audit programs and compares with their `expected.txt` (paths fixed in it).

This branch only keeps these files. It is not meant to be merged.
