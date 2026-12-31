# Search in a log of 1 GB

A small `grep`: it prints the lines of a file that contain a text, or that match a regular expression, and then how many there were. The same program in B#, C# and Blood, over the same log.

```
bench/grep/run.py
bench/grep/run.py --blood ~/.blood/bin/blood --write     with Blood, and puts the tables in this file
```

It needs the .NET SDK with ahead-of-time compilation and `clang`, and 1 GB of disk for the log, which [log.py](log.py) makes up. The log is always the same: the generator has a fixed seed.

<!-- results -->
<!-- end -->

