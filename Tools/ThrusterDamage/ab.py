"""SE-2603 A/B timing: interleaved runs of rig.py (DS) or client.py (offline client), then the
min and median of the probe's per-frame times for each side. No shadow check.

    FLAME_SLOT=30 python3 ab.py <world dir> [--compare fix|disable] [--client] [--replicate]
                                [--reps 5] [--cpus 0-15] [--warmup 1800] [--frames 3600]
                                [--bench] [--out DIR]

--compare fix      FixThrusterDamage off (A) and on (B), the default
--compare disable  vanilla (A) and the thruster damage path skipped (B): the most a fix can save

session_ms  main-thread time of MySession.Update per frame (the whole game update)
damage_ms   MyThrust.ThrustDamageAsync per frame (all flames of all thrusters)
cast_ms     MyThrust.ThrustDamageShapeCast per frame (the Havok shape and query, or the fix's check)

For final numbers follow the timing protocol: an exclusive host pinned to its performance cores,
at least 5 repeats, and report the minimum.
"""

import argparse
import re
import statistics
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
KEYS = ("session_ms", "damage_ms", "cast_ms", "casts", "skipped")


def summary(out: Path) -> dict[str, float]:
    text = (out / "probe.log").read_text(errors="replace")
    line = next(line for line in text.splitlines() if "SUMMARY" in line)
    return {k: float(v) for k, v in re.findall(r"(\w+)=([\d.]+)", line)}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--compare", choices=("fix", "disable"), default="fix")
    ap.add_argument("--client", action="store_true")
    ap.add_argument("--replicate", action="store_true")
    ap.add_argument("--reps", type=int, default=5)
    ap.add_argument("--cpus", default="")
    ap.add_argument("--warmup", type=int, default=1800)
    ap.add_argument("--frames", type=int, default=3600)
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--out", type=Path, default=Path.home() / ".se-test/se2603-ab")
    args = ap.parse_args()

    sides = {
        "fix": {"off": ["--fix", "off"], "on": ["--fix", "on"]},
        "disable": {
            "vanilla": ["--fix", "off"],
            "disabled": ["--fix", "off", "--disable"],
        },
    }[args.compare]
    a, b = sides
    results: dict[str, list[dict[str, float]]] = {a: [], b: []}
    script = HERE / ("client.py" if args.client else "rig.py")
    for rep in range(args.reps):
        for side in (a, b) if rep % 2 == 0 else (b, a):
            out = (
                args.out
                / args.world.name.replace(" ", "")
                / f"{'client-' if args.client else ''}{side}-{rep}"
            )
            command = [
                sys.executable, str(script), str(args.world), *sides[side], "--no-verify",
                "--warmup", str(args.warmup), "--frames", str(args.frames), "--out", str(out),
            ]  # fmt: skip
            if args.cpus:
                command += ["--cpus", args.cpus]
            if args.bench and not args.client:
                command.append("--bench")
            if args.replicate and not args.client:
                command.append("--replicate")
            if subprocess.run(command).returncode != 0:
                print(f"run {side}-{rep} failed, see {out}")
                return 1
            results[side].append(summary(out))
            print(
                f"{side}-{rep}: "
                + " ".join(f"{k}={results[side][-1].get(k, 0):g}" for k in KEYS),
                flush=True,
            )

    print(f"\n{args.world.name}, {args.reps} runs each, ms per frame (min / median)")
    print(f"{'':12}{a:>20}{b:>20}")
    for key in KEYS:
        cells = []
        for side in (a, b):
            values = [r.get(key, 0) for r in results[side]]
            cells.append(f"{min(values):g} / {statistics.median(values):g}")
        print(f"{key:12}{cells[0]:>20}{cells[1]:>20}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
