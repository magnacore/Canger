#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""How long each keystroke takes to show on a slow disk.

    python3 tools/latency.py src/Canger.App/bin/Debug/net10.0/canger

Makes a tree of folders in a temporary directory, starts Canger there on a simulated disk where
every first read costs 80 ms (tools/slowdisk.c), and times a few moves. Give several programs to
compare them; they run side by side. Ends with the reads that kept the interface's own thread
waiting, which should be none.
"""
import os
import subprocess
import sys
import tempfile
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from screen import Session  # noqa: E402


def until(session, seen, limit=30):
    """Milliseconds until something is on the screen; not a number when it never is."""
    start = time.monotonic()
    while time.monotonic() - start < limit:
        if seen():
            return (time.monotonic() - start) * 1000
        session.wait(0.01)
    return float("nan")


def measure(program, shim, work):
    tree = work / "tree"
    for folder in range(40):
        for inner in range(40):
            (tree / f"d{folder:02}" / f"s{inner:02}").mkdir(parents=True)

    log = work / "reads"
    env = {"LD_PRELOAD": str(shim), "SLOWDISK": str(tree), "SLOWLOG": str(log)}
    argv = [program, "--clean", f"--cachedir={work}/cache", "--cmd=set vcs_aware true", str(tree)]
    lines = [program]

    with Session(argv, cwd=str(work), env=env) as s:
        title = lambda: s.screen.rows_text(blank=True)[0].rstrip()
        shown = lambda token: any(token in row for row in s.screen.rows_text())

        lines.append(f"  start until listed   {until(s, lambda: shown('d05')):8.0f} ms")
        for i in range(1, 5):
            s.send("j")
            lines.append(f"  j to d{i:02}             {until(s, lambda: title().endswith(f'd{i:02}')):8.0f} ms")
        s.send("l")
        lines.append(f"  l until listed       {until(s, lambda: shown('s05')):8.0f} ms")

    reads = log.read_text().splitlines()
    stuck = [line for line in reads if "\tMAIN " in line]
    if not reads:
        lines.append("  NOTHING WAS SLOWED: the numbers above mean nothing")
    lines.append(f"  slow reads: {len(reads)}, on the interface's thread: {len(stuck)}")
    lines += [f"    {line}" for line in stuck[:5]]
    return "\n".join(lines)


def main():
    programs = [os.path.abspath(p) for p in sys.argv[1:]]
    if not programs:
        sys.exit(__doc__)

    with tempfile.TemporaryDirectory(prefix="canger-latency-") as temporary:
        root = Path(temporary)
        shim = root / "slowdisk.so"
        subprocess.run(["gcc", "-shared", "-fPIC", "-O2", "-o", shim, HERE / "slowdisk.c",
                        "-ldl", "-lpthread"], check=True)
        works = [root / str(i) for i in range(len(programs))]
        with ThreadPoolExecutor() as pool:
            for report in pool.map(lambda p, w: measure(p, shim, w), programs, works):
                print(report)


if __name__ == "__main__":
    main()
