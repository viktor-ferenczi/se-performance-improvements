"""Summarize paired traces from the Dock Probe world-wakes command."""

import argparse
import math
import os
import shutil
from pathlib import Path

import rig


def summarize(path):
    times, requests, wakes, motion = [], [], [], []
    approach = False
    kept = peak = contacts = 0
    before = None
    for line in path.read_text().splitlines():
        frame, kind, *rest = line.split()
        if int(frame) != len(times):
            raise ValueError(f"{path}: unexpected frame {frame}")
        fields = dict(word.split("=", 1) for word in rest if "=" in word)
        if kind in ("request", "approach"):
            if approach or (kind == "approach" and requests):
                raise ValueError(f"{path}: mixed or repeated approach")
            approach = kind == "approach"
            requests.append((frame, kind, *rest))
        elif kind == "motion":
            x = float(fields["x"])
            if not approach or not math.isfinite(x):
                raise ValueError(f"{path}: invalid approach sample")
            requests.append((frame, kind))
            motion.append(x)
        elif kind == "reorder":
            if before is not None:
                raise ValueError(f"{path}: nested reorder")
            before = int(fields["awake"])
        elif kind == "kept":
            kept += 1
        elif kind == "done":
            wakes.append(int(fields["awake"]) - before)
            before = None
        elif kind == "step":
            times.append(float(fields["ms"]))
            contacts += int(fields["callbacks"])
            peak = max(peak, int(fields["islands"].split(",")[0] or 0))
    if approach and not motion:
        raise ValueError(f"{path}: missing approach samples")
    times.sort()
    if not times or before is not None or not wakes:
        raise ValueError(f"{path}: incomplete trace or no reorders")
    p95, p99 = [times[math.ceil(p * len(times)) - 1] for p in (0.95, 0.99)]
    mass = sum(delta >= 10 for delta in wakes)
    print(
        f"{path.name} frames={len(times)} kept={kept} awake_deltas={wakes} "
        f"mass_wakes={mass} max_awake_in_island={peak} callbacks={contacts} "
        f"p95_ms={p95:.4f} p99_ms={p99:.4f}"
    )
    return (len(times), requests), motion, mass, kept, p95, p99


def compare(baseline, candidate):
    replay, motion, mass, before, p95, p99 = summarize(baseline)
    after, other, after_mass, kept, after95, after99 = summarize(candidate)
    if not replay[1] or replay != after or before:
        raise SystemExit("FAIL unmatched replays or baseline retained a world")
    if motion:
        # X alone cannot establish that the ships followed equivalent paths.
        drift = max(abs(x - y) for x, y in zip(motion, other, strict=True))
        print(
            f"DIAGNOSTIC approach samples={len(motion)} max_x_delta_m={drift:.4f} (no performance verdict)"
        )
        return
    if not kept or mass <= after_mass:
        raise SystemExit("FAIL no reduction in reorders waking at least ten grids")
    if after95 >= p95 or after99 >= p99:
        raise SystemExit("FAIL step percentiles did not both improve")
    print("PASS matched replay, fewer mass wakes and lower step tails")


def checks():
    for name, x, thrust, rotor in [
        ("Target", 0, 0, 0),
        ("Striker", -30, 0, 0),
        ("Ship", 100, 2, 0),
        ("Mate", 170, 0, 0),
        ("Rotor", 250, 0, 1),
        ("Far", -250, 0, 0),
    ]:
        rig.probe(f"spawn {name} 0 7 {thrust} 0 {rotor} {x} 0 0")
    rig.probe("spawn Upper 1 5 0 0 0 350 350 350")
    rig.probe("spawn Lower 1 5 0 0 0 -350 -350 -350")
    rig.probe("dock Ship 1 Mate 0")
    rig.probe("rotor Rotor")
    trace = rig.probe("world-wakes 650 160", 40)
    outcome = rig.probe("world-check", 20)
    print(outcome, flush=True)
    for field in (
        "docked",
        "linked",
        "asleep",
        "control",
        "thrust",
        "moved",
        "ordered",
    ):
        assert rig.fields(outcome)[field] == "True", field
    return trace + "\n" + outcome


def validate(source):
    if rig._alive() or rig.WORLD.is_symlink() or rig.WORLD.resolve() != rig.WORLD:
        raise ValueError("Test server in use or its save path is a symlink")
    if source:
        source = source.resolve()
        if source.is_relative_to(rig.WORLD) or rig.WORLD.is_relative_to(source):
            raise ValueError("Supply a save outside the temporary server world")
        for file in ("Sandbox.sbc", "Sandbox_config.sbc", "SANDBOX_0_0_0_.sbs"):
            if not (source / file).is_file():
                raise ValueError(f"Missing {source / file}")


def run_arm(args, keep):
    validate(args.world)
    if args.world is None:
        rig.prepare_world()
    else:
        if rig.WORLD.exists():
            shutil.rmtree(rig.WORLD)
        shutil.copytree(args.world, rig.WORLD, ignore=shutil.ignore_patterns("*B5"))
    rig.prepare_server(True)
    (rig.DATA / "Performance.cfg").write_text(
        "<PerformanceConfig><PhysicsClusterPadding>500</PhysicsClusterPadding></PerformanceConfig>"
    )
    os.environ["CS_KEEP_WORLDS"] = str(int(keep))
    os.environ["CS_WAKE_DETAIL"] = str(int(args.detail))
    try:
        rig.start(bench=args.world is not None, need_gib=10)
        if args.terrain:
            return rig.probe("world-terrain", 50)
        if args.approach:
            point = " ".join(map(str, args.approach))
            return rig.probe(f"world-wakes 1250 0 {point}", 150)
        if args.world:
            return rig.probe("world-wakes 1560 300", 150)
        return checks()
    finally:
        rig.kill()


def check_behavior(text, terrain, keep, detail):
    last = text.splitlines()[-1]
    result = dict(word.split("=", 1) for word in last.split() if "=" in word)
    if terrain:
        print(last, flush=True)
        assert text.count(" kept ") == (2 if keep else 0)
        final_reorder = text.rsplit(" request ", 1)[1]
        assert " create " in final_reorder
        if detail:
            assert " edit " in final_reorder and " nearest=0 " in final_reorder
            if keep:
                assert " terrain=True" in final_reorder
        assert result["changed"] == "True" and result["static"] == "False"
        assert result["wake"] == "0" and float(result["drop"]) > 1
    else:
        assert text.count(" kept ") == (3 if keep else 0)
        assert " create " in text and float(result["displacement"]) > 1
    return result


def run(args):
    if not __debug__:
        raise SystemExit("Run without -O so regression assertions are enabled")
    validate(args.world)
    mode = "terrain" if args.terrain else "checks"
    if args.world:
        mode = "approach" if args.approach else "replay"
    if args.detail:
        mode += "-detail"
    slot = rig.slot()
    traces = []
    results = []
    try:
        for keep in (False, True):
            text = run_arm(args, keep)
            name = "retained" if keep else "baseline"
            path = rig.PROBE_DIR / f"{mode}-{name}.txt"
            path.write_text(text + "\n")
            print(path, flush=True)
            traces.append(path)
            if args.world is None:
                results.append(check_behavior(text, args.terrain, keep, args.detail))
    finally:
        rig._run(rig.PARALLEL / "slot.sh", "release", slot["SLOT"])
    if args.world:
        compare(*traces)
        return
    before, after = results
    if args.terrain:
        assert before["awakeBeforeReorder"] == after["awakeBeforeReorder"]
        assert abs(float(before["drop"]) - float(after["drop"])) < 0.02
        print("PASS terrain behavior after reorder")
    else:
        assert before["impact"] == after["impact"]
        for key in ("distance", "displacement"):
            assert abs(float(before[key]) - float(after[key])) < 0.01
        print("PASS rotor, docking, controls and impact")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_mutually_exclusive_group()
    modes.add_argument("--world", type=Path)
    modes.add_argument("--terrain", action="store_true")
    modes.add_argument("--compare", nargs=2, type=Path)
    parser.add_argument(
        "--approach",
        nargs=3,
        type=float,
        metavar=("X", "Y", "Z"),
        help="Trace an arriving ship and report X drift (diagnostic only)",
    )
    parser.add_argument(
        "--detail",
        action="store_true",
        help="Include island members and planet edit distances",
    )
    args = parser.parse_args()
    if args.approach and not args.world:
        parser.error("--approach requires --world")
    if args.compare:
        compare(*args.compare)
    else:
        run(args)
