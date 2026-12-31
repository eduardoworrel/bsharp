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

Measured on 2026-12-31, Linux 6.18.44-fc-v5796 x86_64, Intel(R) Xeon(R) Processor @ 2.10GHz, 4 processors. 3 runs of each entry; the median, with the lowest and highest in parentheses. Docker version 29.10.2, build 57d3ebd, k6 1.1.0, B# 5eec2eb.

| | C# | B# | Blood |
|---|---:|---:|---:|
| Score of the challenge: profit with the p99 bonus | 1,840,461 (1,715,755 to 1,881,409) | 1,859,213 (1,844,609 to 1,886,973) | 1,870,797 (1,842,167 to 1,903,323) |
| p99 that the challenge scores, ms | 3.97 (3.87 to 4.94) | 4.40 (3.73 to 5.03) | 4.24 (3.02 to 5.20) |
| Inconsistencies found | 0 | 0 | 0 |
| Payments asked for | 90,527 (90,496 to 90,532) | 90,522 (90,519 to 90,567) | 90,557 (90,539 to 90,565) |
| Payments not processed | 0 (0 to 7,586) | 0 | 0 |
| `POST /payments`, median, ms | 1.02 (0.99 to 1.04) | 0.82 (0.81 to 0.90) | 0.80 (0.67 to 0.86) |
| p99, ms | 3.93 (3.82 to 4.87) | 4.36 (3.68 to 4.97) | 4.18 (2.98 to 5.15) |
| p99.9, ms | 7.25 (6.89 to 10.93) | 8.89 (6.92 to 13.44) | 8.98 (6.95 to 9.67) |
| slowest, ms | 47.9 (18.7 to 48.5) | 23.8 (13.3 to 31.7) | 24.0 (15.0 to 57.3) |
| Memory of the three API containers, peak, MiB | 86.4 (82.2 to 87.9) | 64.1 (55.8 to 70.2) | 19.0 (18.7 to 21.3) |
| at the end, MiB | 81.9 (81.1 to 86.9) | 62.3 (53.7 to 67.8) | 16.3 (16.1 to 18.8) |
| Processor time of the three API containers, s | 89.3 (85.9 to 92.3) | 50.1 (46.0 to 50.5) | 48.7 (44.1 to 51.7) |
| Processor time of everything, s | 113.4 (109.0 to 116.7) | 72.8 (66.9 to 73.3) | 72.0 (65.2 to 76.7) |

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

- **Score and p99 are a tie.** The three medians differ by less than the runs of one entry do. The test asks for about 600 payments a second at most, which none of the entries finds hard, and it scores nothing faster than 11 ms except for a small bonus. It does not say which one is faster.
- **The B# containers use 44% less processor time than the C# ones** for the same payments, and answer the median request a little sooner. In both measures every run of B# was better than every run of C#.
- **They use a quarter less memory**, and here B# is far from the best: Blood needs less than a third of what B# does.
- **C# failed to process payments in one of the three runs**: 7,586, which is why its lowest score is so far down. B# and Blood processed all of them in every run. We did not find out why, and three runs are too few to say how often it happens. In the official final the C# entry lost none.
- The entries are not equal in everything. The C# one was written for the challenge before anyone knew its final test. The other two were written afterwards from its design, and use other HTTP servers and Redis clients.
