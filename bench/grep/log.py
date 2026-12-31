#!/usr/bin/env python3
"""Writes a made-up web server log, always the same for the same size: bench/grep/log.py FILE [GB]"""
import random, sys

PATHS = ["/", "/api/orders", "/api/orders/{}", "/api/customers/{}", "/api/products?page={}", "/cart", "/checkout", "/login", "/static/app.js", "/static/site.css", "/images/{}.webp", "/search?q=caf%C3%A9+{}"]
AGENTS = ["Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36", "Mozilla/5.0 (Macintosh; Intel Mac OS X 14_5) Safari/605.1.15", "Mozilla/5.0 (Linux; Android 15) Mobile", "curl/8.9.1", "Olá-Bot/2.1 (São Paulo)"]
STATUS = [200] * 900 + [304] * 50 + [404] * 30 + [401] * 12 + [500] * 6 + [503] * 2


def block(r, start, count):
    """Lines without their time, which `main` puts in, so that a block can be written many times."""
    lines = []
    for i in range(count):
        path = r.choice(PATHS).format(r.randrange(100000)); status = r.choice(STATUS); method = "POST" if "orders" in path and r.random() < .3 or path in ("/login", "/checkout") else "GET"
        level = "ERROR" if status >= 500 else "WARN" if status >= 400 else "INFO"
        tail = f" error=\"{r.choice(['connection reset by peer', 'deadline exceeded', 'pool exhausted'])}\"" if status >= 500 else ""
        lines.append(f"%s {level} 10.{r.randrange(256)}.{r.randrange(256)}.{r.randrange(256)} \"{method} {path} HTTP/1.1\" {status} {r.randrange(200, 90000)} {r.expovariate(1 / 40):.1f}ms \"{r.choice(AGENTS)}\"{tail}\n")
    return lines


def main():
    size = int(float(sys.argv[2] if len(sys.argv) > 2 else 1) * 1e9); r = random.Random(1); written = second = 0
    blocks = ["".join(block(r, 0, 1000)) for _ in range(200)]
    with open(sys.argv[1], "wb", buffering=1 << 20) as f:
        while written < size:
            # A thousand lines a second, from the start of 2026 on.
            day, s = divmod(second, 86400); stamp = f"2026-01-{day + 1:02}T{s // 3600:02}:{s // 60 % 60:02}:{s % 60:02}Z"
            data = r.choice(blocks).replace("%s", stamp).encode(); written += f.write(data); second += 1


main()
