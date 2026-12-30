# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET 10 SDK with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-30, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.30GHz, 4 processors, 7 runs. B# 566cda5, clang version 18.1.3 (1ubuntu1), .NET 10.0.116, Blood 0.0.28.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 1.0 | 1.8 | 18.6 | 1.0 | 15% |
| [nbody](nbody/): floating point | 219 | 240 | 416 | 212 | 4% |
| [matmul](matmul/): checked array loops | 62.8 | 191 | 228 | 59.6 | 11% |
| [trees](trees/): allocation | 339 | 618 | 610 | 264 | 15% |
| [words](words/): strings and hash table | 102 | 188 | 239 | 59.9 | 42% |
| [sort](sort/): library sort | 197 | 311 | 351 | 374 | 10% |
| [json](json/): JSON of a derived type | 118 | 307 | 731 | 63.6 | 7% |
| [mandelbrot](mandelbrot/): every processor | 189 | 218 | 246 | 201 | 11% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.7 | 3.2 | 24.0 | 1.4 |
| nbody | 1.7 | 3.3 | 25.0 | 1.7 |
| matmul | 9.9 | 11.7 | 33.2 | 9.9 |
| trees | 16.7 | 280.6 | 307.9 | 11.9 |
| words | 66.8 | 168.2 | 196.2 | 51.7 |
| sort | 47.4 | 26.2 | 49.3 | 47.6 |
| json | 29.7 | 157.6 | 200.9 | 25.1 |
| mandelbrot | 1.9 | 3.7 | 27.3 | 2.3 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 11 | 1121 | 81 |
| nbody | 57 | 1141 | 128 |
| matmul | 58 | 1141 | 127 |
| trees | 58 | 1125 | 125 |
| words | 86 | 1435 | 177 |
| sort | 64 | 1129 | 137 |
| json | 140 | 2358 | 251 |
| mandelbrot | 70 | 1344 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 26 (12) | 3 (2) |
| words | 63 (26) | 79 (31) |
| json | 105 (50) | 155 (68) |

<!-- end -->

## Reading the numbers

- A run is the whole process, with its start. The JIT compiles while it runs, so short programs cost it the most.
- B# and Blood check arithmetic for overflow, and all three check array indexes. C# does not check overflow unless asked, and these programs do not ask.
- Blood builds for processors with AVX2 (`x86-64-v3`) by default. B# and C# aot build for any x86-64 processor, and the JIT for the one it runs on.
- C# keeps freed memory until the collector runs, so its peak says how much it was allowed to use, not how much the program needs.
- The JSON code is generated at compile time in all three: `@derive(Json)`, the `System.Text.Json` source generator and `@derive(std.Json)`.
- Differences smaller than the widest spread in the same line mean nothing.
