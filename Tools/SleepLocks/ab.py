"""A/B timing for SE-2601: runs rig.py N times with the Performance checkout --before and N times
with --after (default: this checkout), interleaved, and prints the main thread's busy time per
tick (MySession.Update) for each run and the minimum and median per side.

    SLEEP_SLOT=60 python3 ab.py <world dir> --name NAME --before DIR [--after DIR] [--runs 5]
        [--seconds 180] [--skip 60] [--cpus 0-3,12-15] [--bench] [--option NAME=VALUE]

--before     a checkout without the change, like a worktree of main
--skip S     seconds of probe lines left out after the world is ready (warm-up)
--option     Performance options for both sides
--summary    only print the summary of earlier runs with this name

A run's value is the mean of busy_mean_ms over its 10 s lines after the warm-up. Final numbers
need an exclusive host pinned to its performance cores (--bench --cpus ...).
"""

import argparse
import os
import re
import statistics
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
HOME = Path.home()
SLOT = int(os.environ["SLEEP_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
RUNS = HOME / f".se-test/{TASK}-ds0/runs"
FIELD = re.compile(r"(\w+)=([\d.]+)")


def run_value(tag: str, skip: int) -> dict | None:
    path = RUNS / tag / "ticks.log"
    if not path.exists():
        return None
    lines = [dict(FIELD.findall(l)) for l in path.read_text().splitlines()]
    lines = [l for l in lines[skip // 10 :] if "busy_mean_ms" in l]
    if not lines:
        return None
    mean = lambda k: statistics.fmean(float(l[k]) for l in lines)
    return {
        "lines": len(lines),
        "busy_ms": mean("busy_mean_ms"),
        "busy_p99_ms": mean("busy_p99_ms"),
        "busy_max_ms": max(float(l["busy_max_ms"]) for l in lines),
        # 10 s windows with a tick over 100 ms
        "stalls": sum(float(l["busy_max_ms"]) > 100 for l in lines),
        "ups": mean("ups"),
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--name", required=True)
    ap.add_argument("--runs", type=int, default=5)
    ap.add_argument("--seconds", type=int, default=180)
    ap.add_argument("--skip", type=int, default=60)
    ap.add_argument("--cpus", default=None)
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--before", type=Path, required=True)
    ap.add_argument("--after", type=Path, default=HERE.parents[1])
    ap.add_argument("--summary", action="store_true")
    args = ap.parse_args()

    sides = {"before": args.before, "after": args.after}
    if not args.summary:
        for i in range(args.runs):
            for side, perf in sides.items():
                command = [
                    sys.executable, str(HERE / "rig.py"), str(args.world),
                    "--tag", f"{args.name}-{side}-{i}", "--perf", str(perf),
                    "--seconds", str(args.seconds + args.skip),
                ]  # fmt: skip
                for extra in args.option:
                    command += ["--option", extra]
                if args.cpus:
                    command += ["--cpus", args.cpus]
                if args.bench:
                    command.append("--bench")
                print(f"== {args.name} {side} {i}", flush=True)
                subprocess.run(command, check=False)

    print("side\trun\tlines\tbusy_ms\tbusy_p99_ms\tbusy_max_ms\tstall_windows\tups")
    values = {side: [] for side in sides}
    for side in sides:
        for i in range(args.runs):
            v = run_value(f"{args.name}-{side}-{i}", args.skip)
            if v is None:
                print(f"{side}\t{i}\tmissing")
                continue
            values[side].append(v["busy_ms"])
            print(
                f"{side}\t{i}\t{v['lines']}\t{v['busy_ms']:.3f}\t{v['busy_p99_ms']:.2f}\t{v['busy_max_ms']:.1f}\t{v['stalls']}\t{v['ups']:.2f}"
            )
    for side, v in values.items():
        if v:
            print(
                f"{side}\tmin {min(v):.3f}\tmedian {statistics.median(v):.3f} ms/tick"
            )
    if values["before"] and values["after"]:
        saved = min(values["before"]) - min(values["after"])
        print(f"saved (min - min)\t{saved:.3f} ms/tick")
    return 0


if __name__ == "__main__":
    sys.exit(main())
