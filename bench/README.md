# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET SDK, 10 or later, with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-31, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors, B# 6df4a57, clang version 18.1.3 (1ubuntu1), .NET 10.0.116, Blood 0.0.28, 9 runs.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 1.0 | 2.2 | 25.4 | 1.0 | 42% |
| [nbody](nbody/): floating point | 294 | 324 | 499 | 288 | 53% |
| [matmul](matmul/): checked array loops | 75.9 | 218 | 272 | 66.9 | 80% |
| [trees](trees/): allocation | 350 | 619 | 649 | 355 | 30% |
| [words](words/): strings and hash table | 74.1 | 234 | 307 | 77.6 | 62% |
| [sort](sort/): library sort | 99.8 | 416 | 428 | 499 | 31% |
| [json](json/): JSON of a derived type | 91.6 | 409 | 958 | 80.7 | 57% |
| [mandelbrot](mandelbrot/): every processor | 263 | 290 | 324 | 272 | 11% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.8 | 3.3 | 24.1 | 1.5 |
| nbody | 1.8 | 3.3 | 25.1 | 1.8 |
| matmul | 10.1 | 11.7 | 33.4 | 10.0 |
| trees | 16.8 | 160.9 | 185.9 | 12.0 |
| words | 39.0 | 168.3 | 196.2 | 51.8 |
| sort | 24.7 | 26.2 | 49.4 | 47.7 |
| json | 25.7 | 157.6 | 201.2 | 25.2 |
| mandelbrot | 2.1 | 3.7 | 27.6 | 2.3 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 12 | 1121 | 81 |
| nbody | 56 | 1141 | 128 |
| matmul | 57 | 1141 | 127 |
| trees | 57 | 1125 | 125 |
| words | 78 | 1435 | 177 |
| sort | 64 | 1129 | 137 |
| json | 127 | 2358 | 251 |
| mandelbrot | 70 | 1344 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 26 (12) | 3 (2) |
| words | 62 (26) | 79 (31) |
| json | 105 (50) | 155 (68) |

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
