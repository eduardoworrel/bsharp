#!/usr/bin/env python3
"""Writes runtime/pow10.h: the 128 most significant bits of 10^k for k from -292 to 324, rounded up when they are not exact."""
rows = []
for k in range(-292, 325):
    shift = ((k * 1741647) >> 19) - 127  # floor(log2(10^k)) - 127
    n, d = (10 ** k, 1) if k >= 0 else (1, 10 ** -k)
    if shift > 0: d <<= shift
    else: n <<= -shift
    g, rest = divmod(n, d)
    g += rest != 0
    assert g >> 127 == 1, k
    rows.append("{0x%016xull, 0x%016xull}" % (g >> 64, g & (1 << 64) - 1))
with open("runtime/pow10.h", "w") as f:
    f.write("// Written by eng/pow10.py.\n")
    for i in range(0, len(rows), 3): f.write(", ".join(rows[i:i + 3]) + ",\n")
