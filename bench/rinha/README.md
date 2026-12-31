# Rinha de Backend 2025

The [Rinha de Backend](https://github.com/zanfranceschi/rinha-de-backend-2025) is a Brazilian challenge by Zan Franceschi. In the 2025 edition an API takes payments and hands them to two payment processors that fail and slow down, one of them cheaper than the other, with 1.5 CPUs and 350 MB of memory for everything: at least two instances of the API, the load balancer and the database. The score is the profit of the payments, with a bonus for a p99 under 11 ms and a fine when the summary of the API does not agree with the processors.

The best C# entry of the final came second of all: [RuanPabloCR/Rinha-backend](https://github.com/RuanPabloCR/Rinha-backend), by Ruan Pablo, in .NET 9 compiled ahead of time. Here it runs under the final load test of the challenge beside the same solution written in [B#](bsharp/) and in [Blood](blood/).

**These are not official results.** They come from our machine, which is not the one of the challenge. They only compare entries that ran on the same machine, one after the other.

```
bench/rinha/run.py                          every entry, three runs of each: about an hour
bench/rinha/run.py csharp bsharp --runs 1   some of them
bench/rinha/run.py --write                  puts the table in this file and the measurements in results.json
```

It needs Docker with compose, git, and a `blood` compiler on the `PATH` for its entry.

<!-- results -->

Measured on 2026-12-31, Linux 6.18.44-fc-v5796 x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors. 3 runs of each entry; the median, with the lowest and highest in parentheses. Docker version 29.10.2, build 57d3ebd, k6 1.1.0, B# 34e3aff.

| | C# | B# | Blood |
|---|---:|---:|---:|
| Score of the challenge: profit with the p99 bonus | 1,871,951 (1,839,107 to 1,887,970) | 1,855,463 (1,607,119 to 1,872,660) | 1,890,612 (1,889,497 to 1,893,148) |
| p99 that the challenge scores, ms | 4.12 (3.46 to 4.99) | 4.06 (3.41 to 4.26) | 3.44 (3.27 to 3.56) |
| Inconsistencies found | 0 | 0 | 0 |
| Payments asked for | 90,550 (90,498 to 90,564) | 90,560 (90,541 to 90,565) | 90,574 (90,569 to 90,583) |
| Payments not processed | 0 | 0 (0 to 13,798) | 0 |
| `POST /payments`, median, ms | 0.96 (0.83 to 1.14) | 0.81 (0.72 to 0.86) | 0.68 (0.65 to 0.72) |
| p99, ms | 4.06 (3.42 to 4.92) | 4.00 (3.38 to 4.21) | 3.38 (3.24 to 3.50) |
| p99.9, ms | 9.21 (6.78 to 11.41) | 7.43 (7.19 to 8.44) | 7.11 (6.99 to 7.84) |
| slowest, ms | 30.8 (29.0 to 65.1) | 17.1 (16.6 to 18.1) | 73.6 (20.7 to 99.8) |
| Memory of the three API containers, peak, MiB | 88.1 (83.4 to 90.7) | 52.1 (45.6 to 53.0) | 20.6 (19.8 to 21.2) |
| at the end, MiB | 87.6 (78.9 to 89.6) | 49.7 (45.6 to 51.0) | 18.0 (17.1 to 18.6) |
| Processor time of the three API containers, s | 86.3 (81.7 to 97.8) | 47.7 (36.8 to 48.8) | 42.7 (40.8 to 47.6) |
| Processor time of everything, s | 109.1 (103.0 to 124.3) | 69.7 (54.6 to 70.9) | 63.3 (60.6 to 70.7) |

<!-- end -->

## What runs

- **The C# entry is unchanged**: the image that its author published, named by its digest, and the `docker-compose.yml` and `nginx.conf` that they sent to the challenge.
- **The test is the challenge's**: `rinha-final.js` at a fixed commit, with the number of clients of the final (`MAX_REQUESTS=603`) and the same version of k6, against the payment processors that the challenge published. Only the addresses of three JavaScript libraries change, so that they load from the disk. The test turns the failures of the processors on and off by itself.
- **The B# and Blood entries have the design of the C# one**: three instances behind nginx with its file of settings, taken from the repository of the challenge, a queue of 8,000 payments in memory, eight tasks that send them, Redis with a sorted set of what was paid, one instance that asks the processors for their health every five seconds, the same rule to choose a processor, and the same limits for each container. No code comes from the original, which has no license: they were written from what it does.
- Every run starts new containers. The entries take turns, and the order is reversed in every other round.
- The B# entry speaks to Redis with a [small client](bsharp/redis.bs) of its own, because B# has none. C# uses StackExchange.Redis and Blood its `redis` package.
- "Payments not processed" counts what the API accepted and no processor received by the end. The C# entry drops a payment when both processors are down, and so do the other two.
- Memory is what the containers use, without the page cache, once a second.

## Reading the numbers

- **Score and p99 are a tie between C# and B#**: their medians differ by less than the runs of one entry do. Blood is a little ahead in this measurement, but was not in the first one. The test asks for about 600 payments a second at most and never looks for the limit of an entry, and each millisecond under 11 is worth 2% of the profit. It does not say which language is faster.
- **The B# containers use 45% less processor time than the C# ones** for about the same payments, and every run of B# used less than every run of C#. Blood uses a little less than B#. One run of B# lost payments and had less to do, so leave it out when comparing its time.
- **They use 41% less memory than C#**, but Blood needs less than half of what B# does.
- **Some runs leave payments unprocessed**, and that does not tell the languages apart. In this measurement it was one run of B# (13,798 payments). In the two before, at commits 5eec2eb and 23b4393, it was two of the six runs of C# (7,586 and 3,572), one of the six of Blood (24,276) and none of B#. In six more runs of B# one lost 13,810. A short test of the last two stages, with the B# entry logging its queue, shows how it happens. A processor holds a health request until its window of five seconds opens. The entry asks about every five seconds, so that wait can grow to almost three seconds, and the entry takes it for the time of the processor. If the fallback looks that slow when the last stage begins, the rule that B# took from the C# entry chooses the default processor, which needs two seconds for each payment there. The 24 workers then pay about 12 a second while 570 arrive, and the rest still waits in the queues when the test ends: 8,173 of 23,259 in that short test, none dropped and none failed. The long runs that lost payments were not logged this way, so the same cause is likely for them but not proven, and we did not test it on C# or Blood. We keep the rule, because the entry follows the C# design. In the official final the C# entry lost none.
- The entries are not equal in everything. The C# one was written for the challenge before anyone knew its final test. The other two were written afterwards from its design, and use other HTTP servers and Redis clients.
