# Benchmarks

The same eight programs in B#, C# and [Blood](https://github.com/anomalyco/blood), written the way each language would write them, with the same algorithm and the same output.

```
bench/run.py                          every benchmark, against C#
bench/run.py nbody json --runs 5      some of them
bench/run.py --blood ~/.blood/bin/blood --wasm --write     with Blood and WebAssembly, and puts the tables in this file
```

It needs the .NET 10 SDK with ahead-of-time compilation, `clang`, and a Blood compiler for its column. A program that prints something else than the others stops the run.

<!-- results -->

Measured on 2026-12-30, Linux x86_64, Intel(R) Xeon(R) Processor @ 2.30GHz, 4 processors, 7 runs. B# 104d0c9, clang version 18.1.3 (1ubuntu1), .NET 10.0.116, Blood 0.0.28.

Median time of a whole run, in ms:

|  | B# | C# aot | C# jit | Blood | widest spread |
|---|---:|---:|---:|---:|---:|
| [hello](hello/): start and print a line | 1.0 | 1.7 | 19.0 | 0.9 | 41% |
| [nbody](nbody/): floating point | 221 | 243 | 416 | 213 | 10% |
| [matmul](matmul/): checked array loops | 232 | 197 | 237 | 59.4 | 52% |
| [trees](trees/): allocation | 608 | 720 | 659 | 277 | 37% |
| [words](words/): strings and hash table | 198 | 252 | 249 | 62.5 | 46% |
| [sort](sort/): library sort | 478 | 317 | 357 | 437 | 29% |
| [json](json/): JSON of a derived type | 538 | 311 | 727 | 63.8 | 7% |
| [mandelbrot](mandelbrot/): every processor | 192 | 211 | 245 | 210 | 19% |

Most memory in use, in MiB:

|  | B# | C# aot | C# jit | Blood |
|---|---:|---:|---:|---:|
| hello | 1.7 | 3.2 | 24.0 | 1.5 |
| nbody | 1.8 | 3.2 | 25.0 | 1.8 |
| matmul | 9.8 | 11.7 | 33.4 | 10.0 |
| trees | 21.8 | 280.6 | 308.0 | 12.0 |
| words | 66.3 | 168.2 | 196.2 | 51.8 |
| sort | 47.4 | 26.2 | 49.3 | 47.7 |
| json | 33.0 | 157.5 | 201.1 | 25.2 |
| mandelbrot | 2.2 | 3.7 | 27.4 | 2.3 |

Size of the program, in KiB (the JIT needs the .NET runtime, 70 MB or more):

|  | B# | C# aot | Blood |
|---|---:|---:|---:|
| hello | 9 | 1121 | 81 |
| nbody | 41 | 1141 | 128 |
| matmul | 40 | 1141 | 127 |
| trees | 41 | 1125 | 125 |
| words | 62 | 1435 | 177 |
| sort | 46 | 1129 | 137 |
| json | 77 | 2358 | 251 |
| mandelbrot | 51 | 1344 | 390 |

Size of the WebAssembly module, in KiB (compressed with gzip):

|  | B# | Blood |
|---|---:|---:|
| hello | 168 (47) | 3 (2) |
| words | 261 (75) | 79 (31) |
| json | 287 (85) | 155 (68) |

<!-- end -->

## Reading the numbers

- A run is the whole process, with its start. The JIT compiles while it runs, so short programs cost it the most.
- B# and Blood check arithmetic for overflow, and all three check array indexes. C# does not check overflow unless asked, and these programs do not ask.
- Blood builds for processors with AVX2 (`x86-64-v3`) by default. B# and C# aot build for any x86-64 processor, and the JIT for the one it runs on.
- C# keeps freed memory until the collector runs, so its peak says how much it was allowed to use, not how much the program needs.
- The JSON code is generated at compile time in all three: `@derive(Json)`, the `System.Text.Json` source generator and `@derive(std.Json)`.
- Differences smaller than the widest spread in the same line mean nothing.
