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

No measurement of this version yet.

<!-- end -->

## What runs

- **The C# entry is unchanged**: the image that its author published, named by its digest, and the `docker-compose.yml` and `nginx.conf` that they sent to the challenge.
- **The test is the challenge's**: `rinha-final.js` at a fixed commit, with the number of clients of the final (`MAX_REQUESTS=603`) and the same version of k6, against the payment processors that the challenge published. Only the addresses of three JavaScript libraries change, so that they load from the disk. The test turns the failures of the processors on and off by itself.
- **The B# and Blood entries have the design of the C# one**: three instances behind nginx with its file of settings, taken from the repository of the challenge, a queue of 8,000 payments in memory, eight tasks that send them, Redis with a sorted set of what was paid, one instance that asks the processors for their health every five seconds, the same rule to choose a processor, and the same limits for each container. No code comes from the original, which has no license: they were written from what it does.
- Every run starts new containers. The entries take turns, and the order is reversed in every other round.
- The B# entry speaks to Redis with a [small client](bsharp/redis.bs) of its own, because B# has none. C# uses StackExchange.Redis and Blood its `redis` package.
- "Payments not processed" counts what the API accepted and no processor received by the end. The C# entry drops a payment when both processors are down, and so do the other two.
- Memory is what the containers use, without the page cache, once a second.
