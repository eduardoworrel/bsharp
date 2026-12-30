#!/usr/bin/env python3
"""Type-checks, builds and tests the VS Code extension. Installs its packages when package-lock.json changed since the last time."""
import os, pathlib, subprocess, sys
editor = pathlib.Path(__file__).resolve().parent.parent / "editors/vscode"
stamp, lock = editor / "node_modules/.installed", (editor / "package-lock.json").read_bytes()
npm = "npm.cmd" if os.name == "nt" else "npm"
if not stamp.exists() or stamp.read_bytes() != lock:
    if (code := subprocess.run([npm, "ci", "--no-audit", "--no-fund"], cwd=editor).returncode): sys.exit(code)
    stamp.write_bytes(lock)
sys.exit(subprocess.run([npm, "test"], cwd=editor).returncode)
