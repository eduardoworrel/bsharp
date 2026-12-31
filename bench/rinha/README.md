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

Measured on 2026-12-31, Linux 6.18.44-fc-v5796 x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors. 3 runs of each entry; the median, with the lowest and highest in parentheses. Docker version 29.10.2, build 57d3ebd, k6 1.1.0, B# 23b4393.

| | C# | B# | Blood |
|---|---:|---:|---:|
| Score of the challenge: profit with the p99 bonus | 1,823,501 (1,784,303 to 1,862,479) | 1,862,680 (1,819,559 to 1,887,675) | 1,860,157 (1,386,745 to 1,904,624) |
| p99 that the challenge scores, ms | 4.52 (4.41 to 5.42) | 4.44 (3.30 to 5.30) | 3.50 (3.12 to 4.32) |
| Inconsistencies found | 0 | 0 | 0 |
| Payments asked for | 90,512 (90,486 to 90,515) | 90,537 (90,509 to 90,572) | 90,563 (90,547 to 90,582) |
| Payments not processed | 0 (0 to 3,572) | 0 | 0 (0 to 24,276) |
| `POST /payments`, median, ms | 1.12 (1.00 to 1.27) | 0.87 (0.76 to 1.03) | 0.77 (0.68 to 0.82) |
| p99, ms | 4.45 (4.38 to 5.34) | 4.39 (3.26 to 5.23) | 3.46 (3.06 to 4.27) |
| p99.9, ms | 8.36 (7.65 to 11.18) | 8.52 (5.77 to 9.54) | 6.51 (5.94 to 8.42) |
| slowest, ms | 34.7 (27.8 to 45.5) | 21.7 (19.8 to 47.3) | 18.1 (16.4 to 21.3) |
| Memory of the three API containers, peak, MiB | 85.9 (82.1 to 92.8) | 49.5 (49.4 to 54.1) | 19.8 (19.6 to 23.0) |
| at the end, MiB | 85.1 (79.3 to 91.7) | 47.3 (46.6 to 52.2) | 17.3 (16.9 to 18.6) |
| Processor time of the three API containers, s | 88.4 (74.8 to 99.8) | 46.1 (45.8 to 59.0) | 42.7 (35.3 to 46.3) |
| Processor time of everything, s | 112.8 (94.7 to 126.9) | 67.3 (67.0 to 86.0) | 62.9 (54.0 to 68.7) |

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

- **Score and p99 are a tie.** The three medians differ by less than the runs of one entry do. The test asks for about 600 payments a second at most and never looks for the limit of an entry, and each millisecond under 11 is worth 2% of the profit. It does not say which language is faster.
- **The B# containers use 48% less processor time than the C# ones** for about the same payments, and every run of B# used less than every run of C#. Blood uses a little less than B#. The run of Blood that lost payments had less to do, so leave it out when comparing its time.
- **They use 42% less memory than C#**, but Blood needs less than half of what B# does. In the measurement before this one, at commit 5eec2eb, B# took 64.1 MiB: its server kept more memory for each connection, and this benchmark showed it.
- **Some runs leave payments unprocessed**, and that does not tell the languages apart. In this measurement it was one run of C# (3,572 payments) and one of Blood (24,276). In the one before, one run of C# (7,586). None of the six runs of B# lost any, but six runs are too few to say that it cannot happen: the three entries share the rule that drops a payment when neither processor is known to be well, and the queue that drops what does not fit. We think that the losses come from there, when both processors are slow at the same time, but have not confirmed it. In the official final the C# entry lost none.
- The entries are not equal in everything. The C# one was written for the challenge before anyone knew its final test. The other two were written afterwards from its design, and use other HTTP servers and Redis clients.
