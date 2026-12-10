"""Item flow comparison (SE-2594): reads the probe's totals.tsv of several runs of the same world
and prints, for each item type, the total over all inventories at the last minute every run
reached, and how far each run is from the first one.

    python3 flow.py <run dir> <run dir> [<run dir> ...]

Runs of the same world with the option off twice and on once show the run to run noise next to
the difference the option makes.
"""

import sys
from collections import defaultdict
from pathlib import Path


def load(run: Path) -> dict[int, dict[str, int]]:
    totals = defaultdict(dict)
    for line in (run / "totals.tsv").read_text().splitlines():
        tick, item, raw = line.split("\t")
        totals[int(tick)][item] = int(raw)
    return totals


def main():
    runs = [Path(a) for a in sys.argv[1:]]
    data = [load(r) for r in runs]
    tick = max(set.intersection(*(set(d) for d in data)))
    rows = [d[tick] for d in data]
    items = sorted(set().union(*rows))
    print(f"tick {tick} (minute {tick // 3600}), amounts in items (raw / 1e6)")
    print("item\t" + "\t".join(r.name for r in runs))
    worst = [0.0] * len(runs)
    for item in items:
        values = [row.get(item, 0) / 1e6 for row in rows]
        base = values[0]
        cells = []
        for i, v in enumerate(values):
            rel = 0.0 if base == v else (v - base) / max(abs(base), 1.0)
            worst[i] = max(worst[i], abs(rel))
            cells.append(f"{v:.1f}" + ("" if i == 0 else f" ({rel:+.2%})"))
        print(item + "\t" + "\t".join(cells))
    print(
        "largest relative difference to the first run\t"
        + "\t".join(f"{w:.2%}" for w in worst)
    )


if __name__ == "__main__":
    main()
