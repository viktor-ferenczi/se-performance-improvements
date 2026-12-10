"""A/B timing of FixInventoryMass (SE-2598): runs rig.py N times with the option off and N times
on, interleaved, and prints for each run the time in MyCubeGrid.UpdateInventoryMass per tick
(mass_ms, summed over threads) and the main thread's busy time per tick (MySession.Update),
then the minimum and median per side.

    MASS_SLOT=60 python3 ab.py <world dir> --name NAME [--runs 5] [--seconds 180]
        [--skip 60] [--cpus 0-3,12-15] [--bench] [--option NAME=VALUE]

--skip S     seconds of probe lines left out after the world is ready (warm-up)
--option     more Performance options for both sides
--convert    turns the largest static grid into a ship first (rig.py --convert): the ship path
--summary    only print the summary of earlier runs with this name

A run's value is the mean over its 10 s lines after the warm-up. Final numbers
need an exclusive host pinned to its performance cores (--bench --cpus ...), see the
timing protocol in the PR description.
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
SLOT = int(os.environ["MASS_SLOT"])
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
        "mass_ms": mean("mass_ms"),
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
    ap.add_argument("--convert", action="store_true")
    ap.add_argument("--summary", action="store_true")
    args = ap.parse_args()

    sides = {"off": "FixInventoryMass=false", "on": "FixInventoryMass=true"}
    if not args.summary:
        for i in range(args.runs):
            for side, option in sides.items():
                command = [
                    sys.executable, str(HERE / "rig.py"), str(args.world),
                    "--tag", f"{args.name}-{side}-{i}", "--option", option,
                    "--seconds", str(args.seconds + args.skip),
                ]  # fmt: skip
                for extra in args.option:
                    command += ["--option", extra]
                if args.cpus:
                    command += ["--cpus", args.cpus]
                if args.bench:
                    command.append("--bench")
                if args.convert:
                    command.append("--convert")
                print(f"== {args.name} {side} {i}", flush=True)
                subprocess.run(command, check=False)

    print("side	run	lines	mass_ms	busy_ms	busy_p99_ms	ups")
    values = {side: {"mass": [], "busy": []} for side in sides}
    for side in sides:
        for i in range(args.runs):
            v = run_value(f"{args.name}-{side}-{i}", args.skip)
            if v is None:
                print(f"{side}	{i}	missing")
                continue
            values[side]["mass"].append(v["mass_ms"])
            values[side]["busy"].append(v["busy_ms"])
            print(
                f"{side}	{i}	{v['lines']}	{v['mass_ms']:.4f}	{v['busy_ms']:.3f}	{v['busy_p99_ms']:.2f}	{v['ups']:.2f}"
            )
    for key in ("mass", "busy"):
        for side in sides:
            v = values[side][key]
            if v:
                print(
                    f"{key}	{side}	min {min(v):.4f}	median {statistics.median(v):.4f} ms/tick"
                )
        if values["off"][key] and values["on"][key]:
            saved = min(values["off"][key]) - min(values["on"][key])
            print(f"{key}	saved (min - min)	{saved:.4f} ms/tick")
    return 0


if __name__ == "__main__":
    sys.exit(main())
