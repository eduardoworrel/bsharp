# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET SDK, 10 or later, with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-31, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors, B# 4dc46cf, clang version 18.1.3 (1ubuntu1), .NET 11.0.101, Blood 0.0.28, 9 runs.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 1.6 | 3.2 | 28.9 | 1.4 | 54% |
| [nbody](nbody/): floating point | 323 | 343 | 529 | 307 | 55% |
| [matmul](matmul/): checked array loops | 92.3 | 239 | 301 | 79.9 | 74% |
| [trees](trees/): allocation | 365 | 740 | 750 | 383 | 32% |
| [words](words/): strings and hash table | 80.7 | 251 | 301 | 91.6 | 71% |
| [sort](sort/): library sort | 268 | 423 | 333 | 663 | 29% |
| [json](json/): JSON of a derived type | 108 | 439 | 976 | 90.7 | 79% |
| [mandelbrot](mandelbrot/): every processor | 281 | 289 | 330 | 287 | 12% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.8 | 3.4 | 22.2 | 1.4 |
| nbody | 1.9 | 3.4 | 23.1 | 1.7 |
| matmul | 10.1 | 11.7 | 31.2 | 10.0 |
| trees | 17.0 | 161.0 | 181.2 | 11.9 |
| words | 39.2 | 168.0 | 192.4 | 51.8 |
| sort | 47.6 | 26.3 | 47.3 | 47.6 |
| json | 25.7 | 165.5 | 196.9 | 25.2 |
| mandelbrot | 2.3 | 3.7 | 24.4 | 2.3 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 12 | 1165 | 81 |
| nbody | 56 | 1173 | 128 |
| matmul | 57 | 1173 | 127 |
| trees | 57 | 1173 | 125 |
| words | 78 | 1403 | 177 |
| sort | 63 | 1177 | 137 |
| json | 126 | 2370 | 251 |
| mandelbrot | 69 | 1376 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 26 (12) | 3 (2) |
| words | 62 (26) | 79 (31) |
| json | 106 (50) | 155 (68) |

<!-- end -->

## Larger programs

- [rinha](rinha/): an API under the final load test of the Rinha de Backend 2025, against the best C# entry of that edition.
- [grep](grep/): a search in a log of 1 GB.

## Reading the numbers

- A run is the whole process, with its start. The JIT compiles while it runs, so short programs cost it the most.
- B# and Blood check arithmetic for overflow, and all three check array indexes. C# does not check overflow unless asked, and these programs do not ask.
- Blood builds for processors with AVX2 (`x86-64-v3`) by default. B# and C# aot build for any x86-64 processor, and the JIT for the one it runs on.
- C# keeps freed memory until the collector runs, so its peak says how much it was allowed to use, not how much the program needs.
- The JSON code is generated at compile time in all three: `@derive(Json)`, the `System.Text.Json` source generator and `@derive(std.Json)`.
- Differences smaller than the widest spread in the same line mean nothing.
