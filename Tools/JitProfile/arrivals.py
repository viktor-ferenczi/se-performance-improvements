"""SE-2586: game-thread JIT and tick times around grid arrivals.

    python3 arrivals.py [--window S] LABEL=PROBE_DIR[,SERVER_PROBE_DIR] ...

Each PROBE_DIR is a rig run's probe folder with ticks.tsv and arrivals.tsv (rig.py --spawn N).
For every arrival it sums the game thread's JIT time and methods over the ticks from the one
after the spawn to WINDOW seconds later (default 10) and takes the longest update in them.
For a client joined to a server (rig.py stream) the arrivals come from the server's probe
folder and are put on the client's clock by the probes' ready_epoch.txt, and the window starts
at the spawn. Prints one table row per run with the totals over all arrivals, then one row per arrival and run.
"""

import argparse
import csv
from pathlib import Path


def read_tsv(path: Path) -> list[dict]:
    with path.open() as f:
        return list(csv.DictReader(f, delimiter="\t"))


def ready_epoch(probe: Path) -> float:
    return float((probe / "ready_epoch.txt").read_text())


def measure(
    probe: Path, window: float, arrivals_from: Path | None = None
) -> list[dict]:
    ticks = read_tsv(probe / "ticks.tsv")
    # A client's arrivals are the server's spawns, put on the client's clock
    source = arrivals_from or probe
    offset = ready_epoch(source) - ready_epoch(probe) if arrivals_from else 0.0
    rows = []
    for arrival in read_tsv(source / "arrivals.tsv"):
        start = int(arrival["spawn_frame"])
        t0 = float(arrival["spawn_t_s"]) + offset
        inside = [
            t
            for t in ticks
            # From the tick after the spawn: the spawn tick's interval holds the probe's own
            # work before it, like loading the prefab files
            if (float(t["t_s"]) > t0 if arrivals_from else int(t["frame"]) > start)
            and float(t["t_s"]) <= t0 + window
        ]
        rows.append(
            {
                "index": int(arrival["index"]),
                "prefab": arrival["prefab"],
                "path": arrival["path"],
                "new_types": int(arrival["new_types"]),
                "live_after_ticks": int(arrival["done_frame"]) - start,
                "jit_ms": sum(float(t["jit_interval_ms"]) for t in inside),
                "jit_methods": sum(int(t["jit_interval_methods"]) for t in inside),
                "max_update_ms": max(
                    (float(t["update_ms"]) for t in inside), default=0
                ),
                "over_16": sum(float(t["update_ms"]) > 1000 / 60 for t in inside),
            }
        )
    return rows


def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--window", type=float, default=10)
    ap.add_argument("runs", nargs="+")
    args = ap.parse_args()

    results = {}
    for run in args.runs:
        label, _, folders = run.partition("=")
        folder, _, server = folders.partition(",")
        results[label] = measure(
            Path(folder), args.window, Path(server) if server else None
        )

    print(
        "| run | arrivals | game-thread JIT ms | methods | max update ms | ticks > 16.7 ms |"
    )
    print("|---|---:|---:|---:|---:|---:|")
    for label, rows in results.items():
        print(
            f"| {label} | {len(rows)} | {sum(r['jit_ms'] for r in rows):.1f} "
            f"| {sum(r['jit_methods'] for r in rows)} "
            f"| {max((r['max_update_ms'] for r in rows), default=0):.1f} "
            f"| {sum(r['over_16'] for r in rows)} |"
        )
    print()
    print(
        "| run | # | prefab | path | new block types | live after ticks | JIT ms | methods | max update ms |"
    )
    print("|---|---:|---|---|---:|---:|---:|---:|---:|")
    for label, rows in results.items():
        for r in rows:
            print(
                f"| {label} | {r['index']} | {r['prefab']} | {r['path']} | {r['new_types']} "
                f"| {r['live_after_ticks']} | {r['jit_ms']:.1f} | {r['jit_methods']} "
                f"| {r['max_update_ms']:.1f} |"
            )


if __name__ == "__main__":
    main()
