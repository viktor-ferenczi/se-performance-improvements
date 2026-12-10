"""SE-2603: compares the thruster damage of two scenario runs of the rig, normally fix off and on.

    python3 compare.py <run dir A> <run dir B>

Prints, per scenario target (targets.tsv), its health at every report in both runs, and the
number of thruster damage hits and their total (damage.tsv) per attacker, and what the
flames' queries found (hits.tsv) per thruster. Targets well inside or
outside a flame must match exactly. The game varies a firing flame's length at random every 10
frames, so a target near the tip of a flame can get a few hits more or less in one run. The
scenario puts one armor cube at that tip (armor-tip): its differences are listed but not counted.
Any other difference makes the script exit with 1.
"""

import collections
import sys
from pathlib import Path


def targets(run: Path) -> dict[tuple[str, str, str], list[str]]:
    rows: dict[tuple[str, str, str], list[str]] = collections.defaultdict(list)
    path = run / "targets.tsv"
    if path.exists():
        for line in path.read_text().splitlines():
            frame, case, kind, distance, health = line.split("\t", 4)
            rows[(case, kind, distance)].append(health)
    return rows


def hits(run: Path) -> dict[str, tuple[int, float]]:
    totals: dict[str, list[float]] = collections.defaultdict(lambda: [0, 0.0])
    path = run / "damage.tsv"
    if path.exists():
        for line in path.read_text().splitlines():
            _, target, amount, attacker = line.split("\t")
            totals[f"{attacker} -> {target}"][0] += 1
            totals[f"{attacker} -> {target}"][1] += float(amount)
    return {k: (int(v[0]), v[1]) for k, v in totals.items()}


def flame_hits(run: Path) -> collections.Counter:
    counter = collections.Counter()
    path = run / "hits.tsv"
    if path.exists():
        for line in path.read_text().splitlines():
            _, thrust, target = line.split("\t")
            # A character's id is new in every run
            if target.startswith("MyCharacter "):
                target = "MyCharacter"
            counter[f"{thrust} -> {target}"] += 1
    return counter


def tip_thrusters(run: Path) -> set[str]:
    path = run / "cases.tsv"
    if not path.exists():
        return set()
    return {
        line.split("\t")[4]
        for line in path.read_text().splitlines()
        if line.split("\t")[1].endswith("-tip")
    }


def main() -> int:
    a, b = Path(sys.argv[1]), Path(sys.argv[2])
    differ = 0
    tips = tip_thrusters(a) | tip_thrusters(b)

    def count(key: str) -> int:
        return 0 if key.split(" -> ")[0] in tips else 1

    ta, tb = targets(a), targets(b)
    print(f"targets ({a.name} | {b.name})")
    for key in sorted(set(ta) | set(tb), key=lambda k: int(k[0])):
        same = ta.get(key) == tb.get(key)
        differ += not same and not key[1].endswith("-tip")
        last_a = (ta.get(key) or ["-"])[-1]
        last_b = (tb.get(key) or ["-"])[-1]
        print(
            f"  {'  ' if same else '! '}case {key[0]} {key[1]} {key[2]} m: {last_a} | {last_b}"
        )

    ha, hb = hits(a), hits(b)
    print(
        f"thruster damage hits: {sum(v[0] for v in ha.values())} | {sum(v[0] for v in hb.values())}"
    )
    for key in sorted(set(ha) | set(hb)):
        if ha.get(key) != hb.get(key):
            differ += count(key)
            print(f"  ! {key}: {ha.get(key)} | {hb.get(key)}")
    fa, fb = flame_hits(a), flame_hits(b)
    print(f"flame query hits: {sum(fa.values())} | {sum(fb.values())}")
    for key in sorted(set(fa) | set(fb)):
        if fa.get(key) != fb.get(key):
            differ += count(key)
            print(f"  ! {key}: {fa.get(key)} | {fb.get(key)}")
    print("same" if differ == 0 else f"{differ} differences")
    return 0 if differ == 0 else 1


if __name__ == "__main__":
    raise SystemExit(main())
