# Cinnabar

A cache server that speaks the Redis protocol, written in B#. It is a rewrite of part of [Garnet](https://github.com/microsoft/garnet), Microsoft's cache server in C#: programs that use Redis can use it without a change.

Cinnabar is not a Microsoft product and Microsoft does not endorse it. What it takes from Garnet is under Garnet's MIT license, in [LICENSE-GARNET](LICENSE-GARNET).

```sh
cd apps/cinnabar
../../bsharp run --release                 # listens on 127.0.0.1:6379
../../bsharp build --release -o cinnabar   # or one file with everything in it
./cinnabar --port 7000 --bind 0.0.0.0 --threads 8
redis-cli -p 7000 set greeting hello
```

It is a demonstration, not something to put in production: it has no passwords and no TLS, and it keeps nothing on disk.

## What it does

| | Commands |
|---|---|
| Texts | `GET` `SET` (`EX` `PX` `EXAT` `PXAT` `NX` `XX` `KEEPTTL` `GET`) `SETNX` `SETEX` `PSETEX` `GETSET` `GETDEL` `GETEX` `MGET` `MSET` `MSETNX` `APPEND` `STRLEN` `GETRANGE` `SUBSTR` `SETRANGE` `INCR` `DECR` `INCRBY` `DECRBY` `INCRBYFLOAT` |
| Keys | `DEL` `UNLINK` `EXISTS` `TOUCH` `TYPE` `KEYS` `SCAN` `RENAME` `RENAMENX` `EXPIRE` `PEXPIRE` `EXPIREAT` `PEXPIREAT` `TTL` `PTTL` `EXPIRETIME` `PEXPIRETIME` `PERSIST` |
| Lists | `LPUSH` `RPUSH` `LPUSHX` `RPUSHX` `LPOP` `RPOP` `LLEN` `LRANGE` `LINDEX` `LSET` `LINSERT` `LREM` `LTRIM` `LMOVE` `RPOPLPUSH` |
| Hashes | `HSET` `HMSET` `HSETNX` `HGET` `HMGET` `HGETALL` `HKEYS` `HVALS` `HDEL` `HLEN` `HEXISTS` `HSTRLEN` `HINCRBY` `HINCRBYFLOAT` `HSCAN` |
| Publish and subscribe | `SUBSCRIBE` `UNSUBSCRIBE` `PSUBSCRIBE` `PUNSUBSCRIBE` `PUBLISH` `PUBSUB` |
| Transactions | `MULTI` `EXEC` `DISCARD` |
| Server | `PING` `ECHO` `HELLO` `AUTH` `QUIT` `RESET` `SELECT 0` `CLIENT` `COMMAND` `CONFIG` `INFO` `TIME` `DBSIZE` `FLUSHALL` `FLUSHDB` |

Versions 2 and 3 of the protocol, pipelining, and as many connections as the system allows.

**Not there**, and Garnet has it: cluster and replication, saving to disk, sets, sorted sets, streams, scripts, bitmaps, HyperLogLog, geographic and vector commands, `WATCH`, commands that wait (`BLPOP`), access lists, TLS, databases other than 0, and Garnet's extensions in C#. Commands that are not there answer with an error, as Redis does for a command it does not know.

## How it works

The design is Garnet's where that carries over:

- **Commands run on the thread that reads them**, over a store that all threads share. There is one worker per processor, and each serves many connections with one `Selector`.
- **Texts apart from objects.** A key and its text are one record, as in Garnet's log, so that a `GET` touches two places in memory. Lists and hashes are in a second table.
- **Names of commands are compared as two numbers of 8 bytes**, not as text.
- **One broker for publish and subscribe**, with a queue for each subscriber.

What differs: Garnet's store is Tsavorite, a log that moves from memory to disk and is read without locks. Cinnabar has 1,024 tables in memory with a lock each. Commands that touch several keys as one step (`RENAME`, `LMOVE`, `EXEC`) wait for the other workers and run alone. `MSET` is one step for each key, as in Garnet.

The compiler checks what the original leaves to care: a text lent out of the store cannot outlive the lock that protects it, a buffer cannot be used after it was handed over, and data that two workers reach has to be behind a lock. There is no garbage collector, and so no pauses for one.

## Checks

```sh
../../bsharp test                                # parts, and the whole server over a network in memory
../../bsharp test --sanitize                     # the same, watched for errors in memory
../../bsharp test --sanitize-threads             # and for races
python3 tests/compare.py 6379 7200               # random commands to Cinnabar and to a Redis on port 7200, compared byte by byte
pip install redis && python3 tests/client.py 6379 7200   # the same through redis-py, which nobody changed for this
```

`compare.py` finds the same answers as Redis 8.12.2 in both versions of the protocol, with one known exception: `INCRBYFLOAT` and `HINCRBYFLOAT` calculate with 64 bits where Redis uses 80, so that the last digits of numbers with more than 15 can differ.

## Measurements

Cinnabar, Garnet 2.2.14 (the binaries Microsoft publishes, on .NET 10.0.16) and Redis 8.12.2, on a virtual machine with 4 processors (Xeon at 2.1 GHz, Linux 6.18): 2 for the server and 2 for the load generator. The data is a million keys with 100 bytes each, over 48 connections, with ten `GET`s for each `SET`. Every server ran five times, taking turns, and was warmed up before each measurement. 4,096 at a time is Garnet's own load generator, with its texts of 8 bytes. "Benchmark flags" are the ones Garnet's authors publish numbers with (`--no-pubsub --no-obj --index 1g`), which turn off lists, hashes and publish/subscribe.

| Median of 5 rounds (lowest to highest) | Cinnabar | Garnet | Garnet, benchmark flags | Redis | Redis, I/O threads |
|---|---|---|---|---|---|
| SET and GET, one at a time, ops/s | 199,065 (179,984 to 209,364) | 200,322 (183,141 to 212,435) | 208,490 (185,711 to 218,211) | 176,613 (158,501 to 186,693) | 110,030 (109,723 to 113,479) |
| &nbsp;&nbsp;server CPU per command, µs | 6.75 (6.55 to 7.32) | 9.87 (9.37 to 10.79) | 9.50 (9.14 to 10.66) | 5.65 (5.32 to 6.26) | 10.39 (10.24 to 10.45) |
| SET and GET, 32 at a time, ops/s | 2,579,963 (2,400,868 to 2,637,861) | 2,450,728 (2,142,706 to 2,497,090) | 2,457,034 (2,167,015 to 2,483,258) | 1,513,117 (1,240,885 to 1,563,540) | 1,736,032 (1,613,719 to 1,784,576) |
| &nbsp;&nbsp;server CPU per command, µs | 0.59 (0.58 to 0.60) | 0.76 (0.75 to 0.86) | 0.76 (0.74 to 0.87) | 0.65 (0.64 to 0.78) | 1.03 (1.02 to 1.07) |
| GET, 4096 at a time, ops/s | 3,727,507 (3,535,891 to 3,858,527) | 3,690,577 (3,490,034 to 3,974,831) | 3,428,619 (3,230,452 to 3,605,495) | 2,008,293 (1,923,147 to 2,114,725) | 1,330,136 (1,124,825 to 1,597,121) |
| &nbsp;&nbsp;server CPU per command, µs | 0.51 (0.49 to 0.53) | 0.48 (0.45 to 0.50) | 0.54 (0.51 to 0.55) | 0.49 (0.47 to 0.51) | 1.38 (1.19 to 1.69) |
| SET, 4096 at a time, ops/s | 3,552,269 (3,490,034 to 3,634,156) | 3,469,813 (3,306,765 to 3,647,987) | 3,018,579 (2,922,790 to 3,258,945) | 1,470,695 (1,313,765 to 1,519,827) | 1,112,029 (970,795 to 1,164,790) |
| &nbsp;&nbsp;server CPU per command, µs | 0.53 (0.52 to 0.54) | 0.51 (0.50 to 0.55) | 0.59 (0.57 to 0.62) | 0.68 (0.65 to 0.76) | 1.75 (1.66 to 2.00) |
| At 60,000 ops/s: median, ms | 0.159 (0.151 to 0.167) | 0.143 (0.143 to 0.167) | 0.151 (0.135 to 0.175) | 0.111 (0.111 to 0.127) | 0.151 (0.143 to 0.199) |
| &nbsp;&nbsp;p99, ms | 0.399 (0.375 to 0.439) | 0.503 (0.471 to 0.623) | 0.511 (0.439 to 0.647) | 0.399 (0.359 to 0.463) | 0.591 (0.567 to 0.759) |
| &nbsp;&nbsp;p99.9, ms | 0.591 (0.519 to 0.671) | 0.799 (0.695 to 1.015) | 0.895 (0.679 to 1.279) | 0.647 (0.567 to 0.687) | 1.151 (0.863 to 1.711) |
| &nbsp;&nbsp;server CPU per command, µs | 8.57 (8.44 to 8.91) | 20.27 (19.68 to 21.14) | 21.16 (20.03 to 22.85) | 7.54 (7.34 to 8.01) | 13.31 (13.25 to 14.21) |
| Memory when idle, MB | 3.5 (3.5 to 3.6) | 73.0 (72.6 to 73.2) | 72.2 (71.6 to 72.3) | 8.8 (8.7 to 8.9) | 9.1 (8.9 to 9.1) |
| Memory with a million texts, MB | 162 (161 to 173) | 354 (354 to 356) | 1239 (1239 to 1240) | 174 (174 to 174) | 176 (174 to 176) |
| Memory with 100,000 hashes, MB | 78 (78 to 78) | 387 (378 to 391) | not supported | 44 (44 to 44) | 45 (45 to 45) |
| Start until the first answer, ms | 4.7 (3.9 to 5.1) | 688.6 (673.0 to 852.4) | 674.3 (652.8 to 781.3) | 19.1 (17.4 to 21.5) | 20.8 (18.5 to 24.1) |

Program on disk: Cinnabar 0.7 MB, Redis 5.6 MB, Garnet 27.6 MB and the .NET runtime it needs 75.6 MB.

What this says:

- **Throughput: no difference from Garnet that these runs can show.** The ranges overlap in every row. Both are ahead of Redis, by a little one command at a time and by 1.4 to 2.4 times with many, because Redis runs commands on one thread.
- **Under the same moderate load, Cinnabar uses less than half of Garnet's processor time.** Its slowest answers (p99 and p99.9) came sooner in this comparison, but in a second one the ranges overlapped, so take that as a tie. The medians are close.
- **Memory, start and size are where it is far ahead of Garnet**: about half the memory for the same texts, a fifth for the same hashes, and ready in 5 ms instead of 690.
- **Redis is better at some things**: less processor time per command one at a time, the best median, and hashes in a little more than half the memory.

What it does not say: two processors for the server are few, and Garnet is made for machines with many. How the two compare there was not measured. In the rows with one command at a time the load generator is the limit, not the server, so the processor time per command says more than the throughput. Garnet also does much that Cinnabar does not.

To repeat it, on Linux with nothing else running:

```sh
bench/setup.sh ~/peers     # once: fetches Garnet, Redis and the load generators at these versions
bench/run.py ~/peers       # about 20 minutes; every sample goes to results.json
```

The samples behind the table are in [bench/results.json](bench/results.json). A second comparison of five rounds, with Cinnabar at 23b4393, is in [bench/results-repeat.json](bench/results-repeat.json). The machine was less steady then, and Garnet and Redis, which had not changed, were slower too. Throughput, processor time, memory and start time lead to the same conclusions.
