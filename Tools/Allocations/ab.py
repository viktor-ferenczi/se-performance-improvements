"""Before/after allocation A/B (SE-2592) over the rigs of this folder: runs every world on the
Magnetar DS (rig.py) and/or the offline client (client_test.py) with the Performance checkout
named by --before and with this checkout, interleaved, --repeats times each, then prints the
minimum and median per tick of each figure and whether the behavior counters of state.tsv
match between before and after.

    ALLOC_SLOT=35 python3 ab.py --before ~/perf-main --worlds ~/w/ConveyorHeavy ~/w/ManyLifters \
        [--side ds client] [--repeats 2] [--cpus 0-3,12-15] [--prefix ab] [--report-only]

Allocated bytes and GC counts don't depend on the CPU; GC pause times only count when the
host runs nothing else and --cpus pins the runs to its performance cores.
"""

import argparse
import os
import statistics
import subprocess
import sys
from pathlib import Path

import rig

HERE = Path(__file__).resolve().parent
HOME = Path.home()
RESULTS = {
    "ds": HOME / f".se-test/{rig.TASK}-ds0/results",
    "client": HOME / f".se-test/{rig.TASK}-c0-data/results",
}
FIGURES = [
    ("process_KB", lambda v: v["process_bytes"] / v["ticks"] / 1024),
    ("game_KB", lambda v: v["game_thread_bytes"] / v["ticks"] / 1024),
    ("gen0", lambda v: v["gen0"]),
    ("gen1", lambda v: v["gen1"]),
    ("gen2", lambda v: v["gen2"]),
    ("pause_ms", lambda v: v["pause_ms"]),
]


def label(prefix, side, world, which, i):
    return f"{prefix}-{side}-{world.name}-{which}-{i}"


def run(side, world, lbl, before, cpus, extra):
    script = "rig.py" if side == "ds" else "client_test.py"
    cmd = [sys.executable, str(HERE / script), str(world), "--label", lbl] + extra
    if side == "client":
        cmd = [
            str(HOME / ".local/bin/uv"),
            "run",
            "--no-project",
            "--with",
            "httpx",
        ] + cmd
    if cpus:
        cmd = ["taskset", "-c", cpus] + cmd
    env = dict(os.environ)
    if before:
        env["PERFORMANCE"] = str(before)
    else:
        env.pop("PERFORMANCE", None)
    print(f"== {lbl}", flush=True)
    subprocess.run(cmd, env=env, check=False)


def read(path):
    header, line = path.read_text().splitlines()[:2]
    return dict(zip(header.split("\t"), map(float, line.split("\t"))))


def state(path):
    if not path.exists():
        return {}
    rows = [l.split("\t") for l in path.read_text().splitlines()[1:] if l]
    return {(r[0], r[1]): r[2] for r in rows}


def report(args):
    for side in args.side:
        for world in args.worlds:
            print(f"\n## {side} {world.name}")
            figures = {"before": {}, "after": {}}
            states = {"before": [], "after": []}
            for which in ("before", "after"):
                for i in range(args.repeats):
                    d = RESULTS[side] / label(args.prefix, side, world, which, i)
                    if not (d / "result.tsv").exists():
                        print(f"missing {d.name}")
                        continue
                    v = read(d / "result.tsv")
                    for name, f in FIGURES:
                        figures[which].setdefault(name, []).append(f(v))
                    states[which].append(state(d / "state.tsv"))
            print("figure\tbefore min\tbefore median\tafter min\tafter median")
            for name, _ in FIGURES:
                b, a = figures["before"].get(name, []), figures["after"].get(name, [])
                if b and a:
                    print(
                        f"{name}\t{min(b):.1f}\t{statistics.median(b):.1f}"
                        f"\t{min(a):.1f}\t{statistics.median(a):.1f}"
                    )
            keys = sorted({k for s in states["before"] + states["after"] for k in s})
            for k in keys:
                b = sorted({s.get(k, "-") for s in states["before"]})
                a = sorted({s.get(k, "-") for s in states["after"]})
                mark = "same" if a == b else "DIFFERS"
                print(
                    f"state {k[0]}.{k[1]}\t{mark}\tbefore {','.join(b)}\tafter {','.join(a)}"
                )


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--before", type=Path, required=True)
    ap.add_argument("--worlds", type=Path, nargs="+", required=True)
    ap.add_argument(
        "--side", nargs="+", default=["ds", "client"], choices=["ds", "client"]
    )
    ap.add_argument("--repeats", type=int, default=2)
    ap.add_argument("--cpus", default="")
    ap.add_argument("--prefix", default="ab")
    ap.add_argument("--warmup", type=int, default=3600)
    ap.add_argument("--ticks", type=int, default=7200)
    ap.add_argument("--report-only", action="store_true")
    args = ap.parse_args()
    args.worlds = [w.resolve() for w in args.worlds]

    if not args.report_only:
        extra = ["--warmup", str(args.warmup), "--ticks", str(args.ticks)]
        for i in range(args.repeats):
            for side in args.side:
                for world in args.worlds:
                    for which in ("before", "after"):
                        lbl = label(args.prefix, side, world, which, i)
                        before = args.before.resolve() if which == "before" else None
                        run(side, world, lbl, before, args.cpus, extra)
    report(args)


if __name__ == "__main__":
    main()
