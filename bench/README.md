# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET 10 SDK with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-30, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.30GHz, 4 processors, 7 runs. B# da607de, clang version 18.1.3 (1ubuntu1), .NET 10.0.116, Blood 0.0.28.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 0.9 | 1.8 | 19.8 | 1.0 | 33% |
| [nbody](nbody/): floating point | 218 | 238 | 419 | 211 | 2% |
| [matmul](matmul/): checked array loops | 63.7 | 198 | 232 | 61.7 | 34% |
| [trees](trees/): allocation | 617 | 625 | 640 | 263 | 21% |
| [words](words/): strings and hash table | 156 | 189 | 239 | 60.8 | 19% |
| [sort](sort/): library sort | 207 | 312 | 351 | 372 | 10% |
| [json](json/): JSON of a derived type | 143 | 309 | 734 | 64.1 | 7% |
| [mandelbrot](mandelbrot/): every processor | 199 | 235 | 243 | 202 | 17% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.7 | 3.3 | 24.1 | 1.4 |
| nbody | 1.8 | 3.3 | 24.9 | 1.7 |
| matmul | 9.9 | 11.6 | 33.2 | 9.9 |
| trees | 21.8 | 280.6 | 307.9 | 11.9 |
| words | 66.7 | 168.3 | 196.0 | 51.7 |
| sort | 47.4 | 26.1 | 49.4 | 47.6 |
| json | 31.5 | 157.6 | 200.9 | 25.2 |
| mandelbrot | 2.1 | 3.7 | 27.4 | 2.3 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 11 | 1121 | 81 |
| nbody | 55 | 1141 | 128 |
| matmul | 56 | 1141 | 127 |
| trees | 56 | 1125 | 125 |
| words | 83 | 1435 | 177 |
| sort | 62 | 1129 | 137 |
| json | 132 | 2358 | 251 |
| mandelbrot | 69 | 1344 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 158 (45) | 3 (2) |
| words | 257 (74) | 79 (31) |
| json | 297 (98) | 155 (68) |

<!-- end -->

## Reading the numbers

- A run is the whole process, with its start. The JIT compiles while it runs, so short programs cost it the most.
- B# and Blood check arithmetic for overflow, and all three check array indexes. C# does not check overflow unless asked, and these programs do not ask.
- Blood builds for processors with AVX2 (`x86-64-v3`) by default. B# and C# aot build for any x86-64 processor, and the JIT for the one it runs on.
- C# keeps freed memory until the collector runs, so its peak says how much it was allowed to use, not how much the program needs.
- The JSON code is generated at compile time in all three: `@derive(Json)`, the `System.Text.Json` source generator and `@derive(std.Json)`.
- Differences smaller than the widest spread in the same line mean nothing.
