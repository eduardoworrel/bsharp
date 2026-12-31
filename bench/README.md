# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET SDK, 10 or later, with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-31, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors, 9 runs. B# 5c215c2, clang version 18.1.3 (1ubuntu1), .NET 10.0.116, Blood 0.0.28.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 1.5 | 2.9 | 32.8 | 1.4 | 52% |
| [nbody](nbody/): floating point | 318 | 347 | 520 | 301 | 50% |
| [matmul](matmul/): checked array loops | 76.2 | 219 | 273 | 66.5 | 38% |
| [trees](trees/): allocation | 341 | 616 | 644 | 347 | 33% |
| [words](words/): strings and hash table | 71.6 | 235 | 305 | 73.2 | 51% |
| [sort](sort/): library sort | 257 | 415 | 423 | 625 | 54% |
| [json](json/): JSON of a derived type | 94.4 | 424 | 990 | 87.7 | 62% |
| [mandelbrot](mandelbrot/): every processor | 271 | 304 | 340 | 273 | 13% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.9 | 3.3 | 24.1 | 1.4 |
| nbody | 1.9 | 3.3 | 25.1 | 1.7 |
| matmul | 10.1 | 11.7 | 33.2 | 10.0 |
| trees | 17.0 | 161.0 | 185.8 | 11.9 |
| words | 39.1 | 168.2 | 196.3 | 51.8 |
| sort | 47.7 | 26.2 | 49.4 | 47.6 |
| json | 25.8 | 157.6 | 201.1 | 25.2 |
| mandelbrot | 2.2 | 3.6 | 27.7 | 2.4 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 12 | 1121 | 81 |
| nbody | 56 | 1141 | 128 |
| matmul | 57 | 1141 | 127 |
| trees | 56 | 1125 | 125 |
| words | 78 | 1435 | 177 |
| sort | 62 | 1129 | 137 |
| json | 127 | 2358 | 251 |
| mandelbrot | 69 | 1344 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 26 (12) | 3 (2) |
| words | 62 (26) | 79 (31) |
| json | 106 (50) | 155 (68) |

<!-- end -->

## Reading the numbers

- A run is the whole process, with its start. The JIT compiles while it runs, so short programs cost it the most.
- B# and Blood check arithmetic for overflow, and all three check array indexes. C# does not check overflow unless asked, and these programs do not ask.
- Blood builds for processors with AVX2 (`x86-64-v3`) by default. B# and C# aot build for any x86-64 processor, and the JIT for the one it runs on.
- C# keeps freed memory until the collector runs, so its peak says how much it was allowed to use, not how much the program needs.
- The JSON code is generated at compile time in all three: `@derive(Json)`, the `System.Text.Json` source generator and `@derive(std.Json)`.
- Differences smaller than the widest spread in the same line mean nothing.
