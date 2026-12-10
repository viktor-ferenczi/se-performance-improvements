"""A/B timing of FixSafeZoneLoop and FixDsSoundEmitters (SE-2600): runs rig.py N times with both
options off and N times with both on, interleaved, and prints per run the time per tick in
MySafeZone.UpdateBeforeSimulation (zone_us), in MyEntity3DSoundEmitter.Update (emitter_us) and
the main thread's busy time (MySession.Update), then the minimum and median per side.

    DSSKIPS_SLOT=32 python3 ab.py <world dir> --name NAME [--runs 5] [--seconds 180]
        [--skip 60] [--cpus 0-3,12-15] [--bench] [--option NAME=VALUE]

--skip S     seconds of probe lines left out after the world is ready (warm-up)
--option     more Performance options for both sides
--summary    only print the summary of earlier runs with this name

A run's value is the mean of its 10 s lines after the warm-up. The probe's stopwatches wrap the
two methods on both sides, so their overhead is in both. Final numbers need an exclusive host
pinned to its performance cores (--bench --cpus ...).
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
SLOT = int(os.environ["DSSKIPS_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
RUNS = HOME / f".se-test/{TASK}-ds0/runs"
FIELD = re.compile(r"(\w+)=([\d.]+)")
METRICS = ("zone_us", "emitter_us", "busy_mean_ms")
SIDES = {
    "off": ["FixSafeZoneLoop=false", "FixDsSoundEmitters=false"],
    "on": ["FixSafeZoneLoop=true", "FixDsSoundEmitters=true"],
}


def run_value(tag: str, skip: int) -> dict | None:
    path = RUNS / tag / "ticks.log"
    if not path.exists():
        return None
    lines = [dict(FIELD.findall(l)) for l in path.read_text().splitlines()]
    lines = [l for l in lines[1 + skip // 10 :] if "zone_us" in l]
    if not lines:
        return None
    value = {m: statistics.fmean(float(l[m]) for l in lines) for m in METRICS}
    value["lines"] = len(lines)
    return value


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
    ap.add_argument("--summary", action="store_true")
    args = ap.parse_args()

    if not args.summary:
        for i in range(args.runs):
            for side, options in SIDES.items():
                command = [
                    sys.executable, str(HERE / "rig.py"), str(args.world),
                    "--tag", f"{args.name}-{side}-{i}",
                    "--seconds", str(args.seconds + args.skip), "--warmup", "600",
                ]  # fmt: skip
                for option in options + args.option:
                    command += ["--option", option]
                if args.cpus:
                    command += ["--cpus", args.cpus]
                if args.bench:
                    command.append("--bench")
                print(f"== {args.name} {side} {i}", flush=True)
                subprocess.run(command, check=False)

    print("side\trun\tlines\t" + "\t".join(METRICS))
    values = {side: [] for side in SIDES}
    for side in SIDES:
        for i in range(args.runs):
            v = run_value(f"{args.name}-{side}-{i}", args.skip)
            if v is None:
                print(f"{side}\t{i}\tmissing")
                continue
            values[side].append(v)
            print(
                f"{side}\t{i}\t{v['lines']}\t"
                + "\t".join(f"{v[m]:.3f}" for m in METRICS)
            )
    for metric in METRICS:
        for side, vs in values.items():
            if vs:
                xs = [v[metric] for v in vs]
                print(
                    f"{metric}\t{side}\tmin {min(xs):.3f}\tmedian {statistics.median(xs):.3f}"
                )
    return 0


if __name__ == "__main__":
    sys.exit(main())
