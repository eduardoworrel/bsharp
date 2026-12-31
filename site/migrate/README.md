# What `bsharp migrate` does, for the landing page

- `section.html`: the section, ready to paste (style, markup and script). It uses the page's own classes.
- `preview.html`, not kept in git: the same inside the page’s head, to look at.
- `make.py`: converts `examples/` with the real command, checks that the converted programs print what the C# prints, writes the pages. `--page` only writes the pages again.
- `measure.py`: converts the three libraries and writes `real.json`, with the commit of each.
- Compiler: main at 4854eea. `BSHARP=/path/to/bsharp` for both scripts.
- `examples/3-levenshtein.cs` belongs to Fastenshtein, MIT; its license is beside it and named on the page.
