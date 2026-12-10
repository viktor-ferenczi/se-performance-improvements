"""SE-2596: compares the LockMode traces (modes.tsv) of two rig runs, normally fix off and on.

    python3 compare.py <run dir A> <run dir B> [--slack FRAMES]

Prints, per run, the number of changes by kind, and how many gears went through the same
sequence of modes in both runs. Physics is not deterministic between runs, so ships pushed by
the scenario may touch down a few frames apart; --slack (default 0) is the largest difference
in frames for a change to count as the same. Gears whose sequences differ are listed.
"""

import argparse
import collections
from pathlib import Path


def load(run: Path) -> dict[str, list[tuple[int, str]]]:
    gears: dict[str, list[tuple[int, str]]] = collections.defaultdict(list)
    for line in (run / "modes.tsv").read_text().splitlines():
        frame, gear, old, new = line.split("\t")
        gears[gear].append((int(frame), new))
    return gears


def kinds(run: Path) -> collections.Counter:
    counter = collections.Counter()
    for line in (run / "modes.tsv").read_text().splitlines():
        _, _, old, new = line.split("\t")
        if old != "-":
            counter[f"{old}->{new}"] += 1
    return counter


def same(a: list[tuple[int, str]], b: list[tuple[int, str]], slack: int) -> bool:
    return len(a) == len(b) and all(
        ma == mb and abs(fa - fb) <= slack for (fa, ma), (fb, mb) in zip(a, b)
    )


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("a", type=Path)
    ap.add_argument("b", type=Path)
    ap.add_argument("--slack", type=int, default=0)
    args = ap.parse_args()

    a, b = load(args.a), load(args.b)
    for run in (args.a, args.b):
        print(
            f"{run.name}: "
            + ", ".join(f"{k} {v}" for k, v in sorted(kinds(run).items()))
        )

    gears = sorted(set(a) | set(b))
    differ = [g for g in gears if not same(a.get(g, []), b.get(g, []), args.slack)]
    print(
        f"gears {len(gears)}, same sequence {len(gears) - len(differ)}, different {len(differ)}"
    )
    for gear in differ[:20]:
        print(
            f"  {gear}: {args.a.name} {a.get(gear, [])[:6]}  {args.b.name} {b.get(gear, [])[:6]}"
        )
    return 0 if not differ else 1


if __name__ == "__main__":
    raise SystemExit(main())
