#!/usr/bin/env python3
"""Measures Cinnabar, Garnet and Redis under the same loads, one server at a time.

    bench/setup.sh PEERS                      # once: fetches Garnet, Redis and the load generators
    bench/run.py PEERS [--rounds 5] [--quick] [--only NAMES] [--out results.json]

Every round starts each server afresh, in an order that changes, on processors of its own; the load generators get the others.
A server is loaded and warmed up before it is measured, so that .NET's compiler has done its work.
Needs Linux, at least 4 processors, and nothing else running. The results go to a JSON file, with every sample, and as a table to standard output.
"""
import argparse, json, os, platform, re, socket, statistics, subprocess, sys, tempfile, time

HERE = os.path.dirname(os.path.abspath(__file__))
APP = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(APP))
PORT = 7555
KEYS, VALUE = 1_000_000, 100          # the data: a million keys with 100 bytes each
CONNECTIONS = 48
RATE = 60_000                         # commands per second in the latency test, far below what any of them can do

a = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
a.add_argument("peers"); a.add_argument("--rounds", type=int, default=5); a.add_argument("--quick", action="store_true", help="one round of short tests, to see that it works")
a.add_argument("--only", default="", help="comma-separated names of servers"); a.add_argument("--out", default="results.json")
a = a.parse_args(); a.out = os.path.abspath(a.out)
peers = os.path.abspath(a.peers)
warm, long, rounds = (2, 1, 1) if a.quick else (10, 5, a.rounds)
tmp = tempfile.mkdtemp(prefix="cinnabar-bench-")

cpus = sorted(os.sched_getaffinity(0))
if len(cpus) < 4: sys.exit("needs at least 4 processors")
server_cpus, client_cpus = cpus[:len(cpus) // 2], cpus[len(cpus) // 2:]
on = lambda which: ["taskset", "-c", ",".join(map(str, which))]


def out(*args): return subprocess.run(args, capture_output=True, text=True).stdout.strip()

def build():
    r = subprocess.run([f"{ROOT}/bsharp", "build", "--release", "-o", f"{tmp}/cinnabar"], cwd=APP, capture_output=True, text=True)
    if r.returncode: sys.exit(r.stdout + r.stderr)

garnet = [f"{peers}/garnet/net10.0/GarnetServer", "--port", str(PORT)]
redis = [f"{peers}/redis/src/redis-server", "--port", str(PORT), "--save", "", "--appendonly", "no"]
SERVERS = {
    "Cinnabar": [f"{tmp}/cinnabar", "--port", str(PORT)],
    "Garnet": garnet,                                                             # as it comes
    "Garnet, benchmark flags": garnet + ["--no-pubsub", "--no-obj", "--index", "1g"], # what its authors publish numbers with; turns lists, hashes and pub/sub off
    "Redis": redis,                                                               # as it comes, without saving to disk, which the others do not do either
    "Redis, I/O threads": redis + ["--io-threads", str(len(server_cpus))],
}
if a.only: SERVERS = {n: c for n, c in SERVERS.items() if n in a.only.split(",")} or sys.exit(f"the servers are {', '.join(SERVERS)}")


def ask(*words, connection=None):
    s = connection or socket.create_connection(("127.0.0.1", PORT), 5)
    s.sendall(b"*%d\r\n" % len(words) + b"".join(b"$%d\r\n%s\r\n" % (len(w), w) for w in (str(x).encode() for x in words)))
    r = s.recv(1 << 16)
    if not connection: s.close()
    return r

class Server:
    def __init__(self, name, cpus):
        started = time.perf_counter()
        self.p = subprocess.Popen(on(cpus) + SERVERS[name], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, cwd=tmp)
        while True:
            try:
                if ask("PING").startswith(b"+PONG"): break
            except OSError: pass
            if self.p.poll() is not None or time.perf_counter() - started > 60: sys.exit(f"{name} did not start")
            time.sleep(0.0005)
        self.start_ms = (time.perf_counter() - started) * 1000
    def memory(self):
        time.sleep(0.5)
        return int(re.search(r"VmRSS:\s+(\d+)", open(f"/proc/{self.p.pid}/status").read())[1]) / 1024 # MB
    def cpu(self):
        f = open(f"/proc/{self.p.pid}/stat").read().rsplit(")", 1)[1].split()
        return (int(f[11]) + int(f[12])) / os.sysconf("SC_CLK_TCK")
    def stop(self): self.p.kill(); self.p.wait(); time.sleep(0.3)

def memtier(*args, cpus=client_cpus, server=None):
    file = f"{tmp}/memtier.json"
    before = server and server.cpu()
    r = subprocess.run(on(cpus) + [f"{peers}/memtier_benchmark/memtier_benchmark", "-p", str(PORT), "-t", str(len(cpus)), "-c", str(CONNECTIONS // len(cpus)),
        "-d", str(VALUE), "--key-minimum", "1", "--key-maximum", str(KEYS), "--hide-histogram", "--print-percentiles", "50,99,99.9", "--json-out-file", file, *map(str, args)], capture_output=True, text=True)
    if r.returncode: sys.exit(r.stdout + r.stderr)
    after = server and server.cpu()
    t = json.load(open(file))["ALL STATS"]["Totals"]
    p = t["Percentile Latencies"]
    n = t["Count"]
    return {"ops": t["Ops/sec"], "p50_ms": p["p50.00"], "p99_ms": p["p99.00"], "p999_ms": p["p99.90"], **({"server_cpu_us_per_op": (after - before) * 1e6 / n} if server else {})}

def garnets_own(server, op, batch, *more):
    """Garnet's load generator. It prepares its requests beforehand and hardly looks at the replies, so it can ask for more than memtier can."""
    before = server.cpu()
    r = subprocess.run(on(client_cpus) + ["dotnet", f"{peers}/resp-benchmark/Resp.benchmark.dll", "-p", str(PORT), "--op", op, "-b", str(batch), "-t", str(len(client_cpus)), "--runtime", str(long),
        "--dbsize", str(KEYS), "--totalops", str(1 << 24), "--load-threads", str(len(client_cpus)), *more], capture_output=True, text=True)
    found = re.findall(r"\[Total time\]:.*for ([\d,.]+) ops\s+\[Throughput\]:\s*([\d,.]+)", r.stdout)
    if not found: sys.exit(r.stdout[-3000:] + r.stderr[-3000:])
    n, speed = (float(x.replace(",", "")) for x in found[-1])
    return {"ops": speed, "server_cpu_us_per_op": (server.cpu() - before) * 1e6 / n}

def stolen():
    f = [int(x) for x in open("/proc/stat").readline().split()[1:]]
    return f[7], sum(f[:8])

def measure(name):
    r = {}
    s = Server(name, server_cpus)
    try:
        r["idle_mb"] = s.memory()
        memtier("--ratio", "1:0", "--key-pattern", "P:P", "-n", "allkeys", "--pipeline", 32)
        r["million_texts_mb"] = s.memory()
        mixed = ["--ratio", "1:10"] # one SET for ten GETs
        memtier(*mixed, "--test-time", warm // 2); memtier(*mixed, "--test-time", warm // 2, "--pipeline", 32)
        r["single"] = memtier(*mixed, "--test-time", long, server=s)
        r["pipeline_32"] = memtier(*mixed, "--test-time", long, "--pipeline", 32, server=s)
        r["fixed_rate"] = memtier(*mixed, "--test-time", long, "--rate-limiting", RATE // CONNECTIONS, server=s)
        ask("FLUSHALL")
        garnets_own(s, "GET", 4096)
        r["own_get"] = garnets_own(s, "GET", 4096, "-s")
        r["own_set"] = garnets_own(s, "SET", 4096, "-s")
    finally: s.stop()
    if "flags" not in name: # those flags turn hashes off
        s = Server(name, server_cpus)
        try:
            with socket.create_connection(("127.0.0.1", PORT)) as c: # a hundred thousand hashes of ten fields with 20 bytes each
                f = c.makefile("rb")
                for start in range(0, 100_000, 500):
                    c.sendall(b"".join(b"*22\r\n$4\r\nHSET\r\n$11\r\nuser:%06d\r\n" % k + b"".join(b"$6\r\nfield%d\r\n$20\r\n%020d\r\n" % (j, k * 10 + j) for j in range(10)) for k in range(start, start + 500)))
                    for _ in range(500):
                        if f.readline() != b":10\r\n": sys.exit(f"{name} did not store a hash")
            r["hashes_mb"] = s.memory()
        finally: s.stop()
    starts = []
    for _ in range(1 if a.quick else 4):
        s = Server(name, server_cpus); starts.append(s.start_ms); s.stop()
    r["start_ms"] = statistics.median(starts)
    return r


def size(path): return os.path.getsize(path) if os.path.isfile(path) else sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(path) for f in fs)

print("building Cinnabar", file=sys.stderr)
build()
runtime = re.search(r"Microsoft.NETCore.App (10\S+) \[(.*)\]", out("dotnet", "--list-runtimes"))
aspnet = re.search(r"Microsoft.AspNetCore.App (10\S+) \[(.*)\]", out("dotnet", "--list-runtimes"))
subprocess.run(["strip", "-o", f"{tmp}/redis-stripped", f"{peers}/redis/src/redis-server"], check=True)
result = {
    "date": time.strftime("%Y-%m-%d", time.gmtime()),
    "machine": {"processor": re.search(r"model name\s*:\s*(.*)", open("/proc/cpuinfo").read())[1], "processors": len(cpus), "for_the_server": len(server_cpus), "for_the_load": len(client_cpus),
                "memory_gb": round(os.sysconf("SC_PAGE_SIZE") * os.sysconf("SC_PHYS_PAGES") / 2**30), "system": f"Linux {platform.release()}", "virtual": out("systemd-detect-virt")},
    "versions": {"Cinnabar": out("git", "-C", ROOT, "rev-parse", "--short", "HEAD") + ("+" if out("git", "-C", ROOT, "status", "--porcelain", "--", APP, "lib", "runtime", "src") else ""),
                 "Garnet": out(f"{peers}/garnet/net10.0/GarnetServer", "--version").splitlines()[0], ".NET": runtime[1],
                 "Redis": re.search(r"v=(\S+)", out(f"{peers}/redis/src/redis-server", "--version"))[1], "memtier_benchmark": out(f"{peers}/memtier_benchmark/memtier_benchmark", "--version").splitlines()[0]},
    "load": {"keys": KEYS, "value_bytes": VALUE, "connections": CONNECTIONS, "gets_per_set": 10, "fixed_rate": RATE, "seconds": long, "warm_up_seconds": warm},
    "commands": {n: " ".join(os.path.basename(c[0]).split() + c[1:]) for n, c in SERVERS.items()},
    "program_mb": {"Cinnabar": size(f"{tmp}/cinnabar") / 1e6, "Garnet": size(f"{peers}/garnet/net10.0") / 1e6,
                   ".NET runtime Garnet needs": size(f"{runtime[2]}/{runtime[1]}") / 1e6, "Redis": size(f"{tmp}/redis-stripped") / 1e6},
    "samples": {n: [] for n in SERVERS},
}
steal, total = stolen()
names = list(SERVERS)
for k in range(rounds):
    for n in names[k % len(names):] + names[:k % len(names)]:
        print(f"round {k + 1} of {rounds}: {n}", file=sys.stderr, flush=True)
        result["samples"][n].append(measure(n))
        json.dump(result, open(a.out, "w"), indent=1)
now = stolen()
result["machine"]["time_taken_by_other_guests_percent"] = round(100 * (now[0] - steal) / (now[1] - total), 2)

ROWS = [("SET and GET, one at a time, ops/s", "single", "ops", "{:,.0f}"), ("  server CPU per command, µs", "single", "server_cpu_us_per_op", "{:.2f}"),
        ("SET and GET, 32 at a time, ops/s", "pipeline_32", "ops", "{:,.0f}"), ("  server CPU per command, µs", "pipeline_32", "server_cpu_us_per_op", "{:.2f}"),
        ("GET, 4096 at a time, ops/s", "own_get", "ops", "{:,.0f}"), ("  server CPU per command, µs", "own_get", "server_cpu_us_per_op", "{:.2f}"),
        ("SET, 4096 at a time, ops/s", "own_set", "ops", "{:,.0f}"), ("  server CPU per command, µs", "own_set", "server_cpu_us_per_op", "{:.2f}"),
        (f"At {RATE:,} ops/s: median, ms", "fixed_rate", "p50_ms", "{:.3f}"), ("  p99, ms", "fixed_rate", "p99_ms", "{:.3f}"), ("  p99.9, ms", "fixed_rate", "p999_ms", "{:.3f}"),
        ("  server CPU per command, µs", "fixed_rate", "server_cpu_us_per_op", "{:.2f}"),
        ("Memory when idle, MB", "idle_mb", None, "{:.1f}"), ("Memory with a million texts, MB", "million_texts_mb", None, "{:.0f}"), ("Memory with 100,000 hashes, MB", "hashes_mb", None, "{:.0f}"),
        ("Start until the first answer, ms", "start_ms", None, "{:.1f}")]
result["summary"] = {}
print("| Median of %d rounds (lowest to highest) | %s |" % (rounds, " | ".join(names))); print("|---|" + "---|" * len(names))
for label, key, part, form in ROWS:
    cells = []
    for n in names:
        v = [s[key][part] if part else s[key] for s in result["samples"][n] if key in s]
        if not v: cells.append("not supported"); continue
        m = statistics.median(v)
        result["summary"].setdefault(f"{key}.{part}" if part else key, {})[n] = {"median": m, "min": min(v), "max": max(v)}
        cells.append(form.format(m) + (f" ({form.format(min(v))} to {form.format(max(v))})" if len(v) > 1 else ""))
    print(f"| {label.strip() if not label.startswith(' ') else '&nbsp;&nbsp;' + label.strip()} | {' | '.join(cells)} |")
print("\nProgram: " + ", ".join(f"{n} {m:.1f} MB" for n, m in result["program_mb"].items()))
json.dump(result, open(a.out, "w"), indent=1)
