#!/usr/bin/env python3
"""Sends the same commands to Cinnabar and to another server and compares the answers byte by byte.

    compare.py PORT OTHER_PORT [--rounds N] [--seed S] [--version 2|3] [--ignore-errors] [--one-by-one]

Commands are random, over few keys, so that they meet each other. Answers without an order (HGETALL, KEYS and the like) are
sorted first, and a time left may differ by a little. --ignore-errors compares only that both failed, not the text.
--one-by-one waits for each answer, uses only plain keys and stops a round when a server hangs up; Garnet needs it.
"""
import argparse, random, socket, sys


class Client:
    def __init__(self, port):
        self.s = socket.create_connection(("127.0.0.1", port)); self.s.settimeout(20); self.f = self.s.makefile("rb")
    def send(self, data): self.s.sendall(data)
    def read(self):
        """One answer: (kind, value), with lists inside for arrays."""
        line = self.f.readline()
        if not line: raise EOFError
        kind, rest = line[:1], line[1:-2]
        if kind in b"$=": n = int(rest); return (kind, None if n < 0 else self.f.read(n + 2)[:-2])
        if kind in b"*>~": n = int(rest); return (kind, None if n < 0 else [self.read() for _ in range(n)])
        if kind == b"%": return (kind, [self.read() for _ in range(int(rest) * 2)])
        return (kind, rest)


def encode(words):
    out = [b"*%d\r\n" % len(words)]
    for w in words:
        w = w if isinstance(w, bytes) else str(w).encode()
        out.append(b"$%d\r\n%s\r\n" % (len(w), w))
    return b"".join(out)


KEYS = ["k1", "k2", "k3", "k4", "k5", b"\x00\xff\r\n", ""]
FIELDS = ["f1", "f2", "f3", "7", b"\r\n"]
VALUES = ["", "0", "1", "-1", "10", "99", "hello", "hello world", "3.5", "-0", "+1", "007", " 1", "1e3", "9223372036854775807", "-9223372036854775808", "9223372036854775808",
          b"\x00\x01\x02\xfe", "x" * 40, "y" * 600, "0.1", "nan", "inf"]
NUMBERS = [0, 1, 2, 3, -1, -2, -3, 5, 100, -100, "abc", "1.5", "", "9223372036854775807", "-9223372036854775808", "99999999999999999999"]
FLOATS = ["0.1", "0.2", "1", "-3", "5.25", "1e2", "abc", "", " 1", "1.0"]
TIMES = [100, 1000, 5000, 100000, "abc", 0, -1, "9223372036854775807", 99999999999]
PATTERNS = ["*", "k*", "k?", "k[1-3]", "k[^1-3]", "f*", "?1", "\\k1", "*1*", "", "[k]2", "nothing"]


def commands(r):
    k = lambda: r.choice(KEYS); v = lambda: r.choice(VALUES); f = lambda: r.choice(FIELDS); n = lambda: r.choice(NUMBERS); t = lambda: r.choice(TIMES)
    small = lambda: r.choice(NUMBERS[:10])
    many = lambda g, a=1, b=4: [g() for _ in range(r.randint(a, b))]
    cased = lambda w: r.choice([w, w.lower()])
    table = [
        lambda: ["GET", k()], lambda: ["SET", k(), v()], lambda: ["SET", k(), v()],
        lambda: ["SET", k(), v()] + r.choice([["NX"], ["XX"], ["GET"], ["KEEPTTL"], ["EX", t()], ["PX", t()], ["NX", "XX"], ["XX", "GET"], ["NX", "GET"], ["EX", 100, "KEEPTTL"], ["EX"],
                                              ["foo"], ["EX", 5000, "NX", "GET"], ["ex", "7000", "xx"], ["PXAT", 99999999999999], ["EXAT", 1], ["EX", 10, "PX", 10]]),
        lambda: ["SETNX", k(), v()], lambda: ["SETEX", k(), t(), v()], lambda: ["PSETEX", k(), t(), v()], lambda: ["GETSET", k(), v()], lambda: ["GETDEL", k()],
        lambda: ["GETEX", k()] + r.choice([[], ["PERSIST"], ["EX", t()], ["PX", 50000], ["foo"], ["EX"], ["EX", 10, "PERSIST"]]),
        lambda: ["MGET"] + many(k), lambda: ["MSET"] + sum([[k(), v()] for _ in range(r.randint(1, 3))], []), lambda: ["MSET", k(), v(), k()],
        lambda: ["MSETNX"] + sum([[k(), v()] for _ in range(r.randint(1, 3))], []), lambda: ["MSETNX", k(), v(), k()],
        lambda: ["APPEND", k(), v()], lambda: ["STRLEN", k()], lambda: ["GETRANGE", k(), n(), n()], lambda: ["SUBSTR", k(), small(), small()],
        lambda: ["SETRANGE", k(), r.choice([0, 1, 5, 20, -1, "abc", 536870911, 9999999999]), r.choice(["", "ab", "xyz"])],
        lambda: ["INCR", k()], lambda: ["DECR", k()], lambda: ["INCRBY", k(), n()], lambda: ["DECRBY", k(), n()], lambda: ["INCRBYFLOAT", k(), r.choice(FLOATS)],
        lambda: ["DEL"] + many(k), lambda: ["UNLINK", k()], lambda: ["EXISTS"] + many(k), lambda: ["TOUCH"] + many(k), lambda: ["TYPE", k()],
        lambda: [r.choice(["EXPIRE", "PEXPIRE"]), k(), t()] + r.choice([[], [], ["NX"], ["XX"], ["GT"], ["LT"], ["NX", "GT"], ["GT", "LT"], ["foo"], ["xx", "gt"]]),
        lambda: ["EXPIREAT", k(), r.choice([99999999999, 1, 0, -5, "abc", 88888888888])], lambda: ["PEXPIREAT", k(), r.choice([99999999999000, 1, "9223372036854775807"])],
        lambda: ["EXPIRETIME", k()], lambda: ["PTTL", k()], lambda: ["TTL", k()], lambda: ["PERSIST", k()], lambda: ["KEYS", r.choice(PATTERNS)],
        lambda: ["RENAME", k(), k()], lambda: ["RENAMENX", k(), k()], lambda: ["DBSIZE"],
        lambda: ["LPUSH", k()] + many(v), lambda: ["RPUSH", k()] + many(v), lambda: ["RPUSH", k()] + many(v), lambda: ["LPUSHX", k(), v()], lambda: ["RPUSHX", k(), v()],
        lambda: ["LPOP", k()] + r.choice([[], [], [n()]]), lambda: ["RPOP", k()] + r.choice([[], [], [n()]]), lambda: ["LLEN", k()], lambda: ["LRANGE", k(), n(), n()], lambda: ["LRANGE", k(), 0, -1],
        lambda: ["LINDEX", k(), n()], lambda: ["LSET", k(), n(), v()], lambda: ["LINSERT", k(), r.choice(["BEFORE", "after", "foo"]), v(), v()], lambda: ["LREM", k(), small(), v()],
        lambda: ["LTRIM", k(), n(), n()], lambda: ["LMOVE", k(), k(), r.choice(["LEFT", "right", "foo"]), r.choice(["left", "RIGHT"])], lambda: ["RPOPLPUSH", k(), k()],
        lambda: ["HSET", k()] + sum([[f(), v()] for _ in range(r.randint(1, 3))], []), lambda: ["HSET", k(), f(), v(), f()], lambda: ["HMSET", k(), f(), v()], lambda: ["HSETNX", k(), f(), v()],
        lambda: ["HGET", k(), f()], lambda: ["HMGET", k()] + many(f), lambda: ["HGETALL", k()], lambda: ["HKEYS", k()], lambda: ["HVALS", k()], lambda: ["HDEL", k()] + many(f),
        lambda: ["HLEN", k()], lambda: ["HEXISTS", k(), f()], lambda: ["HSTRLEN", k(), f()], lambda: ["HINCRBY", k(), f(), n()], lambda: ["HINCRBYFLOAT", k(), f(), r.choice(FLOATS)],
        lambda: ["HSCAN", k(), 0] + r.choice([[], ["MATCH", r.choice(PATTERNS)], ["COUNT", 100], ["COUNT", 0], ["foo"], ["COUNT"]]),
        lambda: ["PUBLISH", "ch", v()], lambda: ["PUBSUB", "NUMPAT"], lambda: ["PUBSUB", "CHANNELS"], lambda: ["PUBSUB", "NUMSUB", "a"],
        lambda: ["PING"], lambda: ["PING", v()], lambda: ["PING", 1, 2], lambda: ["ECHO", v()], lambda: ["SELECT", r.choice([0, 0, "abc"])], lambda: ["MULTI"], lambda: ["EXEC"], lambda: ["EXEC"], lambda: ["DISCARD"],
        lambda: ["GET"], lambda: ["SET", "k1"], lambda: ["nope", "a", "b"], lambda: ["HSET", "k1", "f"], lambda: ["CLIENT", "GETNAME"], lambda: ["CLIENT", "SETNAME", r.choice(["me", "a b"])],
        lambda: ["DEL", "k1", "k2", "k3"], lambda: ["SCAN", r.choice(["abc", -1])] , lambda: ["SCAN", 0, "COUNT", 0],
    ]
    while True:
        words = r.choice(table)()
        words[0] = cased(words[0])
        yield words


UNORDERED = {"KEYS", "HKEYS", "HVALS"}
PAIRS = {"HGETALL"}
CLOSE = {"PTTL": 200, "TTL": 1, "DBSIZE": 2}  # DBSIZE counts keys that ended and nobody touched


def normal(name, a):
    kind, v = a
    if name in UNORDERED and isinstance(v, list): return (kind, sorted(v, key=repr))
    if name in PAIRS and isinstance(v, list): return (kind, sorted(zip(v[::2], v[1::2]), key=repr))
    if name == "HSCAN" and isinstance(v, list): return (kind, [v[0], sorted(zip(v[1][1][::2], v[1][1][1::2]), key=repr)])
    return a


def close(a, b):
    """Large numbers with a point: Redis adds with 64 bits of precision, Cinnabar with 96 or 53."""
    try: x, y = float(a), float(b)
    except (ValueError, TypeError): return False
    return b"." in a + b + (b"." if abs(x) > 1e15 else b"") and abs(x - y) <= abs(x) * 1e-15


def same(name, a, b, lax):
    a, b = normal(name, a), normal(name, b)
    if a == b: return True
    if a[0] == b[0] == b"$" and close(a[1], b[1]): return True
    if name == "MGET" and a[0] == b[0] == b"*" and len(a[1]) == len(b[1]): return all(same("GET", x, y, lax) for x, y in zip(a[1], b[1]))
    if a[0] == b[0] == b":" and name in CLOSE: return abs(int(a[1]) - int(b[1])) <= CLOSE[name] and int(a[1]) > 0 and int(b[1]) > 0
    return lax and a[0] == b[0] == b"-"


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("port", type=int); p.add_argument("other", type=int); p.add_argument("--rounds", type=int, default=200); p.add_argument("--seed", type=int, default=1)
    p.add_argument("--version", type=int, default=2); p.add_argument("--ignore-errors", action="store_true"); p.add_argument("--one-by-one", action="store_true"); p.add_argument("--show", type=int, default=30)
    o = p.parse_args()
    total, wrong, seen = 0, 0, set()
    if o.one_by_one: KEYS[:] = KEYS[:5]
    for round in range(o.rounds):
        r = random.Random(o.seed * 100003 + round)
        a, b = Client(o.port), Client(o.other)
        source = commands(r); batch = [["FLUSHALL"]] + [next(source) for _ in range(100)]
        if o.version == 3:
            for c in (a, b): c.send(encode(["HELLO", 3])); c.read()
        data = b"".join(encode(w) for w in batch)
        # One write for Cinnabar in half of the rounds, pieces in the others: how bytes arrive must not matter.
        for c in (a, b):
            if o.one_by_one: pass
            elif round % 2: c.send(data)
            else:
                cuts = sorted(r.randrange(len(data)) for _ in range(20)); last = 0
                for cut in cuts + [len(data)]: c.send(data[last:cut]); last = cut
        history, multi = [], None
        for words in batch:
            name = words[0].upper()
            if o.one_by_one:
                for c in (a, b): c.s.settimeout(2); c.send(encode(words))
            try: x = a.read()
            except (EOFError, OSError): x = (b"!", b"closed")
            try: y = b.read()
            except (EOFError, OSError): y = (b"!", b"closed")
            total += 1; history.append(words)
            if y == (b"+", b"QUEUED") and multi is not None: multi.append(name)
            ok = same(name, x, y, o.ignore_errors)
            if name == "EXEC" and x[1].__class__ is list and y[1].__class__ is list and len(x[1]) == len(y[1]) == len(multi or []):
                ok = all(same(n, i, j, o.ignore_errors) for n, i, j in zip(multi, x[1], y[1]))
            if name == "MULTI" and y == (b"+", b"OK"): multi = []
            if name in ("EXEC", "DISCARD"): multi = None
            if not ok:
                wrong += 1
                what = (name, x[0], y[0], x[1] if x[0] == b"-" else "", y[1] if y[0] == b"-" else "")
                if repr(what) not in seen and len(seen) < o.show:
                    seen.add(repr(what)); print(f"round {round}: {words}\n    {str(x)[:300]}\n    {str(y)[:300]}")
                if x[0] == b"!" or y[0] == b"!": break
    print(f"{total} commands, {wrong} different answers")
    sys.exit(wrong > 0)


main()
