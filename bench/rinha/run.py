#!/usr/bin/env python3
"""Runs entries of the Rinha de Backend 2025 under the challenge's own final test and compares them.

    bench/rinha/run.py [entries] [--runs N] [--write]

The challenge, its payment processors and its load test come from their repository at a fixed commit, and the C# entry is its author's
published image and files, unchanged. Everything runs in Docker with the limits that each entry declares (1.5 CPUs and 350 MB in all).
Entries take turns, each time with new containers. A run takes a little more than five minutes.
It needs Docker with compose, git, and a network. --write puts the tables in README.md and the measurements in results.json.
"""
import argparse, csv, gzip, http.client, json, os, platform, re, shutil, socket, statistics, subprocess, sys, tarfile, threading, time, urllib.request, uuid

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(os.environ.get("XDG_CACHE_HOME", os.path.expanduser("~/.cache")), "bsharp-bench", "rinha")
SOURCES = {  # name: (repository, commit)
    "rinha": ("https://github.com/zanfranceschi/rinha-de-backend-2025", "aa8a43156b2e5755e8f248bf29a66593fa3a6b9c"),
    "jslib": ("https://github.com/grafana/jslib.k6.io", "6e9d40bbf15470ea8ac056d3460982c39417aa99"),
}
BIG = "https://registry.npmjs.org/big.js/-/big.js-7.0.1.tgz"
K6 = "grafana/k6:1.1.0"  # the version of the official runs
CSHARP_IMAGE = "ruanpcr/rinha-backend@sha256:c6deba6f7b75c06777fabcba33982c165524e201c3d1f31b2b51c5e0937a33a8"
AUTHOR = f"{CACHE}/rinha/participantes/RuanPabloCR-Rruim"  # what they sent to the challenge
ENTRIES = {"csharp": "C#", "bsharp": "B#", "blood": "Blood"}
VUS = 603  # MAX_REQUESTS of the official final


def sh(*args, cwd=None, check=True, **kw):
    r = subprocess.run(args, cwd=cwd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, **kw)
    if check and r.returncode: sys.exit(f"{' '.join(args)}\n{r.stdout[-4000:]}")
    return r.stdout


def fetch():
    for name, (url, commit) in SOURCES.items():
        d = f"{CACHE}/{name}"
        if os.path.isdir(d) and sh("git", "rev-parse", "HEAD", cwd=d, check=False).strip() == commit: continue
        shutil.rmtree(d, ignore_errors=True); os.makedirs(d); print("fetching", url, file=sys.stderr)
        sh("git", "init", "-q", cwd=d); sh("git", "fetch", "-q", "--depth", "1", url, commit, cwd=d); sh("git", "checkout", "-q", "FETCH_HEAD", cwd=d)
    if not os.path.exists(f"{CACHE}/big.mjs"):
        with tarfile.open(fileobj=urllib.request.urlopen(BIG), mode="r|gz") as t:
            for m in t:
                if m.name == "package/big.mjs": open(f"{CACHE}/big.mjs", "wb").write(t.extractfile(m).read())
    # The load test as it is, but its libraries come from the disk, so that a run does not depend on another network.
    test = f"{CACHE}/test"; os.makedirs(test, exist_ok=True); shutil.copy(f"{CACHE}/big.mjs", f"{test}/big.js")
    for lib in ("k6-summary/0.1.0", "k6-utils/1.4.0", "httpx/0.1.0"): shutil.copy(f"{CACHE}/jslib/lib/{lib}/index.js", f"{test}/{lib.split('/')[0]}.js")
    for f in ("rinha-final.js", "requests.js"):
        s = open(f"{CACHE}/rinha/rinha-test/{f}").read()
        s = re.sub(r"https://jslib\.k6\.io/([\w-]+)/[\d.]+/index\.js", r"./\1.js", s); s = re.sub(r"https://cdn\.jsdelivr\.net/npm/big\.js@[\d.]+/big\.min\.js", "./big.js", s)
        if "https://" in s.replace("https://mikemcl", ""): sys.exit(f"{f} still loads something from the network")
        open(f"{test}/{f}", "w").write(s)


def folder(entry):
    """The compose file of an entry. The author's image is named by its digest, so that a later push does not change what runs."""
    if entry != "csharp": return f"{HERE}/{entry}"
    d = f"{CACHE}/csharp"; shutil.rmtree(d, ignore_errors=True); os.makedirs(d)
    shutil.copy(f"{AUTHOR}/nginx.conf", d); shutil.copy(f"{AUTHOR}/docker-compose.yml", d); sh("docker", "pull", "-q", CSHARP_IMAGE); sh("docker", "tag", CSHARP_IMAGE, "ruanpcr/rinha-backend:latest")
    return d


class Docker(http.client.HTTPConnection):
    def __init__(self): super().__init__("localhost", timeout=10)
    def connect(self): self.sock = socket.socket(socket.AF_UNIX); self.sock.connect("/var/run/docker.sock")


class Watch(threading.Thread):
    """Memory of each container, without the page cache that it could give back, once a second, and its processor time."""
    def __init__(self, containers): super().__init__(daemon=True); self.containers, self.samples, self.done = containers, [], threading.Event()
    def one(self, name):
        c = Docker(); c.request("GET", f"/containers/{name}/stats?stream=false&one-shot=true"); s = json.loads(c.getresponse().read()); c.close()
        m = s["memory_stats"]; cached = m["stats"].get("total_inactive_file", m["stats"].get("inactive_file", 0))
        return (m["usage"] - cached) / 2**20, s["cpu_stats"]["cpu_usage"]["total_usage"] / 1e9
    def run(self):
        start = time.time()
        while True:
            last = self.done.is_set()
            try: self.samples.append((round(time.time() - start, 1), {n: self.one(n) for n in self.containers}))
            except (OSError, KeyError, ValueError) as e: print("no sample:", repr(e), file=sys.stderr)
            if last: return
            self.done.wait(1)


def percentile(values, p): return values[min(len(values) - 1, int(len(values) * p))]


def measure(entry, where, vus=VUS):
    processors = f"{CACHE}/rinha/payment-processor"
    compose = ["docker", "compose", "-p", f"rinha-{entry}"]
    def down():
        sh(*compose, "down", "-v", "--remove-orphans", cwd=where, check=False); sh("docker", "compose", "down", "-v", cwd=processors, check=False)
    down()
    try:
        sh("docker", "compose", "up", "-d", cwd=processors); sh(*compose, "up", "-d", cwd=where)
        for _ in range(15):
            time.sleep(5)
            try:
                if urllib.request.urlopen("http://localhost:9999/payments-summary", timeout=3).status == 200: break
            except OSError: pass
        else: sys.exit(f"{entry} does not answer\n{sh(*compose, 'logs', cwd=where)[-4000:]}")
        services = json.loads(sh(*compose, "config", "--format", "json", cwd=where))["services"]
        watch = Watch([s["container_name"] for s in services.values()]); watch.start()
        out = f"{CACHE}/out"; shutil.rmtree(out, ignore_errors=True); os.makedirs(out); os.chmod(out, 0o777)
        log = sh("docker", "run", "--rm", "--network", "host", "-v", f"{CACHE}/test:/test/rinha-test:ro", "-v", f"{out}:/test/participantes/{entry}", "-w", "/test/rinha-test", K6,
                 "run", "-q", "-e", f"MAX_REQUESTS={vus}", "-e", f"PARTICIPANT={entry}", "-e", f"TOKEN={uuid.uuid4()}", "--out", f"csv=/test/participantes/{entry}/samples.csv.gz", "rinha-final.js", check=False)
        watch.done.set(); watch.join()
        if not os.path.exists(f"{out}/final-results.json"): sys.exit(f"the load test of {entry} failed\n{log[-4000:]}")
        official = json.load(open(f"{out}/final-results.json"))
        times = []
        with gzip.open(f"{out}/samples.csv.gz", "rt") as f:
            for r in csv.DictReader(f):
                if r["metric_name"] == "http_req_duration" and r["url"].endswith(":9999/payments"): times.append(float(r["metric_value"]))
        times.sort(); first, last = watch.samples[0][1], watch.samples[-1][1]
        apis = [s["container_name"] for n, s in services.items() if "api" in n]
        def memory(sample, names): return sum(sample[n][0] for n in names)
        logs = sh(*compose, "logs", "--no-log-prefix", cwd=where, check=False)
        return {
            "entry": ENTRIES[entry], "given_up": len(re.findall(r"failed to process payment", logs, re.I)), "official_p99_ms": float(official["p99"]["valor"][:-2]), "profit": official["total_liquido"], "inconsistencies": official["multa"]["composicao"]["num_inconsistencias"],
            "requested": official["lag"]["num_pagamentos_solicitados"], "processed": official["lag"]["num_pagamentos_total"], "failed_requests": official["pagamentos_solicitados"]["qtd_falha"],
            "default": official["pagamentos_realizados_default"]["num_pagamentos"], "fallback": official["pagamentos_realizados_fallback"]["num_pagamentos"],
            "post_ms": {"p50": percentile(times, .5), "p99": percentile(times, .99), "p99.9": percentile(times, .999), "max": times[-1]},
            "api_memory_mib": {"peak": max(memory(s, apis) for _, s in watch.samples), "end": memory(last, apis)}, "all_memory_mib": {"peak": max(memory(s, s) for _, s in watch.samples)},
            "api_cpu_s": sum(last[n][1] - first[n][1] for n in apis), "all_cpu_s": sum(last[n][1] - first[n][1] for n in last),
            "api_memory_over_time": [[t, round(memory(s, apis), 1)] for t, s in watch.samples[::5]],
        }
    finally: down()


def report(results, rounds):
    names = list(dict.fromkeys(r["entry"] for r in results))
    def cell(entry, get, form):
        v = sorted(get(r) for r in results if r["entry"] == entry); m = form(statistics.median(v)); lo, hi = form(v[0]), form(v[-1])
        return m if lo == hi else f"{m} ({lo} to {hi})"
    ms = lambda v: f"{v:.2f}"; whole = lambda v: f"{v:,.0f}"; one = lambda v: f"{v:.1f}"
    rows = [
        ("Score of the challenge: profit with the p99 bonus", lambda r: r["profit"], whole), ("p99 that the challenge scores, ms", lambda r: r["official_p99_ms"], ms),
        ("Inconsistencies found", lambda r: r["inconsistencies"], whole), ("Payments asked for", lambda r: r["requested"], whole), ("Payments not processed", lambda r: r["requested"] - r["processed"], whole),
        ("`POST /payments`, median, ms", lambda r: r["post_ms"]["p50"], ms), ("p99, ms", lambda r: r["post_ms"]["p99"], ms), ("p99.9, ms", lambda r: r["post_ms"]["p99.9"], ms), ("slowest, ms", lambda r: r["post_ms"]["max"], one),
        ("Memory of the three API containers, peak, MiB", lambda r: r["api_memory_mib"]["peak"], one), ("at the end, MiB", lambda r: r["api_memory_mib"]["end"], one),
        ("Processor time of the three API containers, s", lambda r: r["api_cpu_s"], one), ("Processor time of everything, s", lambda r: r["all_cpu_s"], one)]
    t = ["| | " + " | ".join(names) + " |", "|---|" + "---:|" * len(names)] + [f"| {n} | " + " | ".join(cell(e, g, f) for e in names) + " |" for n, g, f in rows]
    cpu = next((l.split(":")[1].strip() for l in open("/proc/cpuinfo") if l.startswith("model name")), platform.processor())
    commit = sh("git", "rev-parse", "--short", "HEAD", cwd=HERE).strip()
    head = f"Measured on {time.strftime('%Y-%m-%d')}, {platform.system()} {platform.release()} {platform.machine()}, {cpu}, {os.cpu_count()} processors. {rounds} runs of each entry; the median, with the lowest and highest in parentheses. {sh('docker', '--version').strip()}, k6 1.1.0, B# {commit}."
    return head, "\n".join(t)


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("entries", nargs="*"); p.add_argument("--runs", type=int, default=3); p.add_argument("--vus", type=int, default=VUS); p.add_argument("--write", action="store_true"); p.add_argument("--save")
    o = p.parse_args(); entries = o.entries or [e for e in ENTRIES if e == "csharp" or os.path.isdir(f"{HERE}/{e}")]
    if set(entries) - set(ENTRIES): p.error(f"unknown entry; there are {', '.join(ENTRIES)}")
    os.makedirs(CACHE, exist_ok=True); fetch()
    os.environ["NGINX_CONF"] = f"{AUTHOR}/nginx.conf"  # every entry runs behind nginx as the C# one set it up
    where = {e: folder(e) for e in entries}
    for e in entries:
        if e != "csharp": print("building", e, file=sys.stderr); sh(f"{HERE}/build.sh", e)
    sh("docker", "pull", "-q", K6); sh("docker", "compose", "pull", "-q", cwd=f"{CACHE}/rinha/payment-processor")
    results = []
    for i in range(o.runs):
        for e in entries if i % 2 == 0 else reversed(entries):
            r = measure(e, where[e], o.vus); results.append(r)
            print(json.dumps({k: v for k, v in r.items() if k != "api_memory_over_time"}), file=sys.stderr, flush=True)
            if o.save: json.dump(results, open(o.save, "w"), indent=1)
    head, text = report(results, o.runs); print(head, text, sep="\n\n")
    if o.write:
        json.dump({"about": head, "runs": results}, open(f"{HERE}/results.json", "w"), indent=1)
        f = f"{HERE}/README.md"; s = open(f).read()
        open(f, "w").write(re.sub(r"(<!-- results -->\n).*(<!-- end -->)", lambda m: f"{m[1]}\n{head}\n\n{text}\n\n{m[2]}", s, flags=re.S))


if __name__ == "__main__": main()
