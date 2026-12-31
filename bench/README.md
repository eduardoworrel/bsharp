# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET 10 SDK with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-31, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors, 9 runs. B# f298fb0, clang version 18.1.3 (1ubuntu1), .NET 10.0.116, Blood 0.0.28.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 1.1 | 2.4 | 27.0 | 1.0 | 51% |
| [nbody](nbody/): floating point | 281 | 318 | 480 | 270 | 84% |
| [matmul](matmul/): checked array loops | 79.6 | 203 | 252 | 65.6 | 46% |
| [trees](trees/): allocation | 312 | 574 | 601 | 324 | 8% |
| [words](words/): strings and hash table | 99.8 | 220 | 279 | 69.1 | 56% |
| [sort](sort/): library sort | 240 | 392 | 403 | 475 | 38% |
| [json](json/): JSON of a derived type | 129 | 407 | 953 | 79.4 | 68% |
| [mandelbrot](mandelbrot/): every processor | 276 | 316 | 353 | 293 | 21% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.7 | 3.3 | 24.1 | 1.3 |
| nbody | 1.8 | 3.3 | 25.0 | 1.6 |
| matmul | 9.9 | 11.7 | 33.2 | 9.9 |
| trees | 16.9 | 160.9 | 185.8 | 12.0 |
| words | 38.2 | 168.2 | 196.2 | 51.8 |
| sort | 47.4 | 26.1 | 49.2 | 47.5 |
| json | 29.8 | 157.5 | 201.0 | 25.2 |
| mandelbrot | 2.3 | 3.7 | 27.5 | 2.3 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 12 | 1121 | 81 |
| nbody | 56 | 1141 | 128 |
| matmul | 57 | 1141 | 127 |
| trees | 57 | 1125 | 125 |
| words | 79 | 1435 | 177 |
| sort | 63 | 1129 | 137 |
| json | 129 | 2358 | 251 |
| mandelbrot | 70 | 1344 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 26 (12) | 3 (2) |
| words | 60 (25) | 79 (31) |
| json | 101 (48) | 155 (68) |

<!-- end -->

## Reading the numbers

- A run is the whole process, with its start. The JIT compiles while it runs, so short programs cost it the most.
- B# and Blood check arithmetic for overflow, and all three check array indexes. C# does not check overflow unless asked, and these programs do not ask.
- Blood builds for processors with AVX2 (`x86-64-v3`) by default. B# and C# aot build for any x86-64 processor, and the JIT for the one it runs on.
- C# keeps freed memory until the collector runs, so its peak says how much it was allowed to use, not how much the program needs.
- The JSON code is generated at compile time in all three: `@derive(Json)`, the `System.Text.Json` source generator and `@derive(std.Json)`.
- Differences smaller than the widest spread in the same line mean nothing.
