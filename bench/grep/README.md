# Search in a log of 1 GB

A small `grep`: it prints the lines of a file that contain a text, or that match a regular expression, and then how many there were. The same program in B#, C# and Blood, over the same log.

```
bench/grep/run.py
bench/grep/run.py --blood ~/.blood/bin/blood --write     with Blood, and puts the tables in this file
```

It needs the .NET SDK with ahead-of-time compilation and `clang`, and 1 GB of disk for the log, which [log.py](log.py) makes up. The log is always the same: the generator has a fixed seed.

<!-- results -->

Measured on 2026-12-31, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors, B# 55ca934, clang version 18.1.3 (1ubuntu1), .NET 11.0.101, Blood 0.0.28, 9 runs, ripgrep 14.1.0. The log has 1.00 GB and 7,791,000 lines (SHA-256 `a9f7661a9262aaed…`).

Seconds for the whole run, median (fastest to slowest):

|  | B# | C# aot | C# jit | C# bytes, aot | Blood | ripgrep |
|---|---:|---:|---:|---:|---:|---:|
| a text in 0.3% of the lines | 0.51 (0.49 to 0.65) | 1.51 (1.41 to 2.15) | 1.63 (1.54 to 1.71) | 0.45 (0.43 to 0.46) | 1.01 (0.97 to 1.46) | 0.17 (0.14 to 0.21) |
| a text in 20% of the lines | 0.53 (0.50 to 0.63) | 1.59 (1.45 to 1.83) | 1.69 (1.60 to 2.26) | 0.51 (0.47 to 0.66) | 0.97 (0.85 to 1.29) | 0.30 (0.29 to 0.60) |
| a regular expression with a fixed text in it | 1.21 (1.16 to 1.63) | 2.94 (2.76 to 3.51) | 2.16 (2.01 to 2.41) | none | 1.05 (1.01 to 1.67) | 0.76 (0.73 to 0.91) |
| a regular expression of digits only | 1.30 (1.26 to 1.42) | 2.32 (2.24 to 2.56) | 2.33 (2.20 to 3.05) | none | 2.94 (2.84 to 3.12) | 1.31 (1.29 to 1.39) |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | C# bytes, aot | Blood | ripgrep |
|---|---:|---:|---:|---:|---:|---:|
| a text in 0.3% of the lines | 2.3 | 135.1 | 159.2 | 3.6 | 2.4 | 959.7 |
| a text in 20% of the lines | 2.3 | 135.1 | 159.1 | 3.6 | 2.4 | 959.8 |
| a regular expression with a fixed text in it | 2.3 | 135.2 | 162.7 | none | 2.7 | 960.0 |
| a regular expression of digits only | 2.3 | 135.2 | 162.4 | none | 2.6 | 960.1 |

<!-- end -->

## Reading the numbers

- **Plain text**: B# takes about a third of the time of the usual C# program and 2 MB of memory instead of 135 MB or more. Its lines are views into the buffer that was read. C# decodes every line to UTF-16 and makes a string of it, which the collector takes back later.
- **C# can avoid that**: [grep_bytes.cs](grep_bytes.cs) stays in bytes, and is a little faster than B# with almost as little memory. It takes twice as many lines and handles the buffer by hand. .NET has no regular expressions over bytes, so that program has only the plain text search.
- **Regular expressions**: B# takes about half the time of C#. It turns the pattern into an automaton whose states are made as the text needs them, and follows the text one byte at a time, without decoding it. When every match contains a fixed text (` /api/orders/`), it looks for that first; there Blood is somewhat faster than B#. With digits only it is the other way around, and Blood takes more than twice as long.
- **This benchmark changed B#.** In the first measurement, at commit e826c3d, B# lost with regular expressions: 2.81 s with the fixed text and 9.10 s with digits only, almost four times as long as C#. Its matcher followed every alternative step by step. The automaton came after that. It is part of the library, and nothing in it is made for this log.
- ripgrep is there to show what a tool made only for this does. It maps the whole file, and those pages count as its memory.
- The file is in the memory of the system before the runs start, so the disk does not count.
