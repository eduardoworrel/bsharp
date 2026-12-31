# Demos

Two pages to try in a browser. They are static files: any web server can publish them.

```sh
demos/build.py                      # both, in out/demos
demos/build.py board -o site        # one of them
python3 -m http.server -d out/demos # to look at them
```

The particles need the .NET 10 SDK with `dotnet workload install wasm-tools`, for the side in C#.

## [Board](board)

A board of cards that are dragged between lists. [board.bs](board/board.bs) is the whole program, with its tests, and the same file runs in a page, in a terminal and in a native window. `board/screenshots.sh` takes the pictures of the last two.

## [Particles](particles)

Particle Life, written in B# ([world.bs](particles/bsharp/world.bs)) and in C# ([World.cs](particles/csharp/World.cs)) with the same lines, side by side. The visitor's machine measures both.

What makes the comparison fair:

- The files differ in seven lines: a comment, `mut` in five methods, and how C# keeps an array where the page can read it. Positions are equal to the last bit after 80 steps, and the page checks it.
- One [script](particles/page/side.js) loads and draws both, and each has a worker of its own. They load one after the other.
- C# is compiled ahead of time with LLVM at `-O3`, with SIMD, and trimmed as far as .NET 10 allows ([Particles.csproj](particles/csharp/Particles.csproj)). B# is built with `--release`, without SIMD, and also checks whole numbers for overflow.
- The limit is the largest world whose step takes 1/60 of a second, with the other side stopped.

Measured on 2026-12-31 with Chromium 159 on Linux, Intel Xeon at 2.30 GHz with 4 processors, the files on the same machine, three times:

|  | B# | C# |
|---|---:|---:|
| Download, not compressed | 37 KB | 6.3 MB |
| Download with gzip | 17 KB | 2.0 MB |
| Until the first picture, without a network | 15 to 23 ms | 119 to 134 ms |
| Calculation in each frame, 4,700 particles | 2.8 to 2.9 ms | 3.0 ms |
| Particles that fit in 60 frames per second | 28,900 to 29,300 | 26,100 to 27,000 |

Speed is almost the same, because the browser compiles both to machine code and the work is arithmetic over arrays. The size is what differs: C# brings a runtime with a garbage collector. This program allocates nothing while it runs, so it does not show what a collector costs.

Particle Life was made popular by Hunar Ahmad, after Clusters by Jeffrey Ventrella. This code is our own; the programs in C# that we found need a graphics card or a desktop window.
