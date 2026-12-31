# The page that presents B#

`index.html` is made by `build.py` from `template.html` and from results that are in this repository. Do not edit it by hand.

```sh
eng/b.sh                                     # the compiler
site/cases/check.py                          # the five bugs: C# builds them, B# refuses them
site/build.py                                # index.html
demos/build.py -o site/demos                 # the two demos that the page opens, not kept in git
python3 -m http.server -d site               # to look at it
```

- The figures come from `bench/README.md`, `bench/grep/README.md`, `bench/rinha/results.json`, `apps/cinnabar/bench/results.json`, `packages/jotter/README.md`, `demos/README.md` and `migrate/real.json`. After a new measurement, run `build.py` again and read the sentences in `template.html` around the charts: some of them repeat a number.
- A difference smaller than the spread between runs is a tie, and the page shows where B# loses.
- `compare/` has the same function in the three languages. `migrate/` has the section about the converter.
