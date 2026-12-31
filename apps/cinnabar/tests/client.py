#!/usr/bin/env python3
"""Uses servers through redis-py, a client nobody changed for Cinnabar, and
checks that all of them give the same results.

    pip install redis
    python3 tests/client.py 7100 7200     # Cinnabar and a Redis, both running

It empties the servers it is pointed at.
"""
import sys
import threading

import redis


def use(port, version):
    c = redis.Redis(port=port, protocol=version, decode_responses=True)
    out = []
    say = out.append
    c.flushall()
    say(c.ping())
    say(c.set("a", "1", ex=100, nx=True)); say(c.set("a", "2", nx=True)); say(c.set("a", "é", get=True)); say(c.get("a"))
    say(c.ttl("a")); say(c.expire("a", 50)); say(c.ttl("a")); say(c.persist("a")); say(c.ttl("nothing"))
    say(c.incr("n", 5)); say(c.decr("n")); say(c.incrbyfloat("f", 1.5)); say(c.append("a", "tail")); say(c.strlen("a"))
    say(c.mset({"x": 1, "y": 2})); say(c.mget("x", "none", "y")); say(c.exists("x", "y", "z")); say(c.delete("x", "z"))
    say(c.rpush("l", *range(10))); say(c.lrange("l", 2, -3)); say(c.lpop("l", 2)); say(c.lmove("l", "m", "LEFT", "RIGHT"))
    say(c.llen("l")); say(c.lset("l", 0, "first")); say(c.linsert("l", "BEFORE", "first", "zero")); say(c.lrange("l", 0, -1))
    say(c.hset("h", mapping={"name": "B#", "year": 2026})); say(c.hgetall("h")); say(c.hincrby("h", "year", 1))
    say(c.hmget("h", "name", "none")); say(c.hdel("h", "name")); say(sorted(c.hkeys("h")))
    say(sorted(c.scan_iter(match="?"))); say(c.type("h")); say(c.dbsize())
    c.mset({f"scan:{i}": i for i in range(500)}); say(len(set(c.scan_iter(match="scan:*", count=50))))
    try: c.lpush("a", 1)
    except redis.ResponseError as e: say(str(e))
    with c.pipeline(transaction=False) as p:
        for i in range(1000): p.incr("many")
        say(p.execute()[-1])
    with c.pipeline(transaction=True) as p:
        p.set("t", 1); p.incr("t"); p.lpush("t", 1)
        r = p.execute(raise_on_error=False); say([str(x) for x in r])
    # Publish and subscribe, with a second connection publishing.
    s = c.pubsub(); s.subscribe("news"); s.psubscribe("n*")
    say([s.get_message(timeout=5) for _ in range(2)])
    say(c.publish("news", "hello")); say([s.get_message(timeout=5) for _ in range(2)])
    s.close()
    # Many connections adding to the same number.
    def add():
        mine = redis.Redis(port=port, protocol=version)
        for _ in range(50): mine.incr("shared")
        mine.close()
    ts = [threading.Thread(target=add) for _ in range(40)]
    [t.start() for t in ts]; [t.join() for t in ts]
    say(c.get("shared"))
    big = "x" * (8 << 20)
    c.set("big", big); say(c.get("big") == big)
    say("redis_version" in c.info()); say(c.client_setname("me")); say(c.client_getname())
    c.flushall()
    return out


ports = [int(p) for p in sys.argv[1:]]
bad = 0
for version in (2, 3):
    first = use(ports[0], version)
    for other in ports[1:]:
        second = use(other, version)
        different = [(i, a, b) for i, (a, b) in enumerate(zip(first, second)) if a != b]
        for i, a, b in different: print(f"RESP{version}, result {i}: {ports[0]} says {a!r}, {other} says {b!r}")
        bad += len(different)
    print(f"RESP{version}: {len(first)} results from each server")
print(f"{bad} differences")
sys.exit(1 if bad else 0)
