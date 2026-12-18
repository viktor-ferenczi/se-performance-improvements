"""SE-2835 grid add report: the hitch of each grid add and the time of its phases.

    python3 gridadd.py <probe dir> [--after TICKS] [--phases] [--server <server probe dir> [--window S]]

Reads the probe's arrivals.tsv (rig.py --clone or --spawn), ticks.tsv and, if the probe timed
the phases (rig.py --phases), phases.tsv. For each add it takes the ticks from the one that
started it to TICKS (default 120) after the one that finished it and prints the longest tick
(interval_ms, the whole frame, as the add runs in the game's invoke queue between updates),
the time over 16.7 ms summed over the window and the game thread's JIT in it. --phases adds
the game thread's time per phase in the window and the other threads' (the parallel init).
For a client joined to a server (rig.py stream) --server names the server's probe folder: the
adds are the server's, put on the client's clock by both probes' ready_epoch.txt, and the window
is the WINDOW seconds (default 10) after the server's add, the time the grid takes to stream in.
The last lines are the medians per grid over the repeats, without the first add of each grid
(JIT warmup), which are the numbers to compare.
"""

import argparse
import csv
import statistics
from collections import defaultdict
from pathlib import Path

BUDGET = 1000 / 60


def read(path: Path) -> list[dict]:
    with open(path, newline="") as f:
        return list(csv.DictReader(f, delimiter="\t"))


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("probe", type=Path)
    ap.add_argument("--after", type=int, default=120)
    ap.add_argument("--phases", action="store_true")
    ap.add_argument("--server", type=Path)
    ap.add_argument("--window", type=float, default=10)
    args = ap.parse_args()

    source = args.server or args.probe
    arrivals = [a for a in read(source / "arrivals.tsv") if a["done_frame"]]
    tick_rows = read(args.probe / "ticks.tsv")
    ticks = {int(t["frame"]): t for t in tick_rows}
    if args.server:
        epoch = lambda p: float((p / "ready_epoch.txt").read_text())
        offset = epoch(args.server) - epoch(args.probe)
        for a in arrivals:
            t0 = float(a["spawn_t_s"]) + offset
            inside = [
                int(t["frame"])
                for t in tick_rows
                if t0 < float(t["t_s"]) <= t0 + args.window
            ]
            a["spawn_frame"], a["done_frame"] = (
                (min(inside), max(inside) - args.after) if inside else (-1, -1)
            )
        arrivals = [a for a in arrivals if int(a["spawn_frame"]) >= 0]
    phases = defaultdict(list)
    phase_file = args.probe / "phases.tsv"
    if phase_file.exists():
        for p in read(phase_file):
            phases[int(p["frame"])].append(p)

    load = phases.get(-1, [])
    if load and args.phases:
        print("World load phases (ms, calls):")
        for p in load:
            print(
                f"  {p['thread']:5} {p['phase']:34} {float(p['ms']):10.1f} {p['calls']:>8}"
            )
        print()

    per_grid = defaultdict(list)
    for a in arrivals:
        first, last = int(a["spawn_frame"]), int(a["done_frame"]) + args.after
        window = [ticks[f] for f in range(first, last + 1) if f in ticks]
        if not window:
            continue
        longest = max(window, key=lambda t: float(t["interval_ms"]))
        over = sum(max(0.0, float(t["interval_ms"]) - BUDGET) for t in window)
        jit = sum(max(0.0, float(t["jit_interval_ms"])) for t in window)
        row = {
            "max": float(longest["interval_ms"]),
            "over": over,
            "jit": jit,
            "phases": defaultdict(float),
        }
        for f in range(first, last + 1):
            for p in phases.get(f, []):
                row["phases"][(p["thread"], p["phase"])] += float(p["ms"])
        per_grid[a["prefab"]].append(row)
        print(
            f"#{a['index']:>2} {a['prefab'][:32]:32} {a['path']:10} {int(a['blocks']):6} blocks: "
            f"max frame {row['max']:7.1f} ms at {longest['frame']} (add done {a['done_frame']}), "
            f"over budget {over:7.1f} ms, JIT {jit:6.1f} ms"
        )
        if args.phases:
            for (thread, name), ms in sorted(row["phases"].items()):
                if ms >= 0.5:
                    print(f"      {thread:5} {name:34} {ms:9.1f}")

    print("\nMedian per grid without its first add:")
    for name, rows in per_grid.items():
        rest = rows[1:] or rows
        print(
            f"  {name[:32]:32} n={len(rest)} max frame {statistics.median(r['max'] for r in rest):7.1f} ms, "
            f"over budget {statistics.median(r['over'] for r in rest):7.1f} ms"
        )
        if args.phases:
            keys = sorted({k for r in rest for k in r["phases"]})
            for key in keys:
                ms = statistics.median(r["phases"].get(key, 0.0) for r in rest)
                if ms >= 0.5:
                    print(f"      {key[0]:5} {key[1]:34} {ms:9.1f}")


if __name__ == "__main__":
    main()
