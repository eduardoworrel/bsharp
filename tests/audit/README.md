# Scope audit

Small programs written by hand to check B# against its scope document and to try to break the compiler. Most of them must not compile.

- `run.py` runs them all with `--sanitize` and compares with `expected.txt`. It is not part of `eng/test.py`.
- Numbered files (`01` to `47`) are the smallest cases of the gaps reported to the compiler, with a name that says what each one shows.
- The other prefixes are rounds of variations: `p_` first round, `u_`, `z_` second, `x`, `y`, `i`, `e`, `w_` third, `q` and `s` fourth, `g_` fifth, `h` and `ok3` sixth.
- `MEMORY` in `expected.txt` marks a program that compiles and then misuses memory, and `COMPILER-CRASH` one that breaks the compiler. Both are open bugs.

`expected.txt` records what happened, not what should happen: some programs use names that B# does not have.

`stress.bs` has five tasks that allocate and free each other's objects: build it with `--release` too, to exercise that allocator. The files in `tests/` are for `bsharp test`, and are not in `expected.txt`: `leak.bs` must fail with a memory leak, and `cancel_and_shrink.bs` must fail only in `bad`.
