# Search in a log of 1 GB

A small `grep`: it prints the lines of a file that contain a text, or that match a regular expression, and then how many there were. The same program in B#, C# and Blood, over the same log.

```
bench/grep/run.py
bench/grep/run.py --blood ~/.blood/bin/blood --write     with Blood, and puts the tables in this file
```

It needs the .NET SDK with ahead-of-time compilation and `clang`, and 1 GB of disk for the log, which [log.py](log.py) makes up. The log is always the same: the generator has a fixed seed.

<!-- results -->

Measured on 2026-12-31, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors, B# e826c3d, clang version 18.1.3 (1ubuntu1), .NET 11.0.101, Blood 0.0.28, 9 runs, ripgrep 14.1.0. The log has 1.00 GB and 7,791,000 lines (SHA-256 `a9f7661a9262aaed…`).

Seconds for the whole run, median (fastest to slowest):

|  | B# | C# aot | C# jit | C# bytes, aot | Blood | ripgrep |
|---|---:|---:|---:|---:|---:|---:|
| a text in 0.3% of the lines | 0.54 (0.51 to 1.22) | 1.51 (1.42 to 2.19) | 1.65 (1.58 to 1.76) | 0.46 (0.43 to 0.63) | 1.01 (0.97 to 1.09) | 0.17 (0.14 to 0.19) |
| a text in 20% of the lines | 0.55 (0.51 to 0.64) | 1.51 (1.45 to 1.69) | 1.67 (1.61 to 1.97) | 0.49 (0.46 to 0.69) | 0.88 (0.85 to 1.03) | 0.30 (0.28 to 0.32) |
| a regular expression with a fixed text in it | 2.81 (2.60 to 3.08) | 2.81 (2.73 to 3.63) | 2.06 (1.97 to 2.36) | none | 1.04 (0.99 to 1.29) | 0.76 (0.72 to 1.03) |
| a regular expression of digits only | 9.10 (8.82 to 11.72) | 2.47 (2.27 to 2.85) | 2.29 (2.24 to 2.61) | none | 2.92 (2.85 to 3.41) | 1.32 (1.27 to 1.73) |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | C# bytes, aot | Blood | ripgrep |
|---|---:|---:|---:|---:|---:|---:|
| a text in 0.3% of the lines | 2.3 | 135.0 | 159.2 | 3.5 | 2.4 | 959.8 |
| a text in 20% of the lines | 2.3 | 135.0 | 159.2 | 3.5 | 2.4 | 959.7 |
| a regular expression with a fixed text in it | 2.3 | 135.2 | 162.6 | none | 2.7 | 960.0 |
| a regular expression of digits only | 2.3 | 135.1 | 162.4 | none | 2.5 | 960.0 |

<!-- end -->

## Reading the numbers

- **Plain text**: B# takes about a third of the time of the usual C# program and 2 MB of memory instead of 135 MB or more. Its lines are views into the buffer that was read. C# decodes every line to UTF-16 and makes a string of it, which the collector takes back later.
- **C# can avoid that**: [grep_bytes.cs](grep_bytes.cs) stays in bytes, and is a little faster than B# with almost as little memory. It takes twice as many lines and handles the buffer by hand. .NET has no regular expressions over bytes, so that program has only the plain text search.
- **B# loses with regular expressions.** When the pattern has a fixed text that every match contains (` /api/orders/`), B# looks for that first and ties with C# compiled ahead of time, but the C# JIT and Blood are faster. With digits only there is nothing to look for, and B# takes almost four times as long as C# and three times as long as Blood: its matcher follows every alternative step by step, while .NET compiles the pattern and Blood turns it into an automaton before it starts.
- ripgrep is there to show what a tool made only for this does. It maps the whole file, and those pages count as its memory.
- The file is in the memory of the system before the runs start, so the disk does not count.
