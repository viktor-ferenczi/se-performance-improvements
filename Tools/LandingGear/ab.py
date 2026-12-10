"""SE-2596 A/B timing: interleaved runs of rig.py with FixLandingGear off and on, no shadow check,
then the min and median of the probe's per-frame times for each side.

    GEAR_SLOT=34 python3 ab.py <world dir> [--reps 5] [--cpus 0-15] [--warmup 1800] [--frames 3600]
                               [--storm] [--bench] [--out DIR]

session_ms  main-thread time of MySession.Update per frame (the whole game update)
query_ms    MyPhysics.ExecuteParallelRayCasts per frame (the queued box queries, all callers)
search_ms   FindBodyParallel per frame, summed over threads (the fix's check and the queuing)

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
KEYS = ("session_ms", "query_ms", "search_ms", "searches", "skipped")


def summary(out: Path) -> dict[str, float]:
    text = (out / "probe.log").read_text(errors="replace")
    line = next(line for line in text.splitlines() if "SUMMARY" in line)
    return {k: float(v) for k, v in re.findall(r"(\w+)=([\d.]+)", line)}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--reps", type=int, default=5)
    ap.add_argument("--cpus", default="")
    ap.add_argument("--warmup", type=int, default=1800)
    ap.add_argument("--frames", type=int, default=3600)
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--storm", action="store_true")
    ap.add_argument("--out", type=Path, default=Path.home() / ".se-test/se2596-ab")
    args = ap.parse_args()

    results: dict[str, list[dict[str, float]]] = {"off": [], "on": []}
    for rep in range(args.reps):
        for fix in ("off", "on") if rep % 2 == 0 else ("on", "off"):
            out = (
                args.out
                / args.world.name.replace(" ", "")
                / f"{'storm-' if args.storm else ''}{fix}-{rep}"
            )
            command = [
                sys.executable, str(HERE / "rig.py"), str(args.world), "--fix", fix, "--no-verify",
                "--warmup", str(args.warmup), "--frames", str(args.frames), "--out", str(out),
            ]  # fmt: skip
            if args.cpus:
                command += ["--cpus", args.cpus]
            if args.bench:
                command.append("--bench")
            if args.storm:
                command.append("--storm")
            if subprocess.run(command).returncode != 0:
                print(f"run {fix}-{rep} failed, see {out}")
                return 1
            results[fix].append(summary(out))
            print(
                f"{fix}-{rep}: "
                + " ".join(f"{k}={results[fix][-1].get(k, 0):g}" for k in KEYS),
                flush=True,
            )

    print(f"\n{args.world.name}, {args.reps} runs each, ms per frame (min / median)")
    print(f"{'':12}{'off':>20}{'on':>20}")
    for key in KEYS:
        cells = []
        for fix in ("off", "on"):
            values = [r.get(key, 0) for r in results[fix]]
            cells.append(f"{min(values):g} / {statistics.median(values):g}")
        print(f"{key:12}{cells[0]:>20}{cells[1]:>20}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
