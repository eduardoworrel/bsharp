# Files kept for whoever continues

[HANDOFF.md](../HANDOFF.md) says what the state of the project is. These files are not part of the product and no suite runs them.

- `requests/`: the smallest program of each request or bug sent to the compiler, by area. Every file went through `bsharp check` on main 9707574 on 2026-12-30.
  - `testing/3-test-needs.bs` (`needs` on a `test`) was left out on purpose: tests use `provide`. `collections/2-this-move.bs` (`this move` receivers) and `collections/7-conditional-clone.bs` are also refused, and no note says whether they should be.
  - Refused on purpose: `audit/01` to `12`, `21`, `24`, `30`, `40`, `41`, `43`, `45` to `47`; `bench/2`; `collections/1`, `3`, `4a`, `4b`, `11`, `14`; `http/6`. `collections/17` uses the class `Hash`, now called `Digest`.
  - `audit/48` to `50` are open bugs, added later and not run here: `null!` for a function type, `x!` on an item lent by a query, `default!` of a generic `T`.
  - The rest compiles. Only compilation was checked for them, not their output.
- `compiler/attack/`: programs that try to break ownership and null checks. `handoff/compiler/attack/run.sh 's*'` runs a group with sanitizers. Most should be refused; what matters is that none compiles and then misuses memory. `old` and `old3` are earlier rounds.
- `compiler/perf/`: the JSON benchmark in phases, in B# and in Blood. Arguments: count, then 0 (create), 1 (also write), 2 (also read) or 3 (B# only, read twice).
- `compiler/cmp.sh "command args" ...`: best of 7 runs of each command, in ms.

A larger set, 300 programs with a runner, is in `tests/audit` on the branch `claude/project-thread-v5kjs5`.
