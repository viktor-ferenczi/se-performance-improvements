"""Compares the steps.tsv of two scenario runs (rig.py or client_test.py --scenario), one with
FixInventoryMass off and one with it on, grid by grid and step by step.

    python3 compare_steps.py <off run dir> <on run dir>

Rows whose inventory mass differs between the runs (production kept running) can't be compared
and are counted apart. For the rest every value must match exactly. Exit code 1 when one
differs.
"""

import sys
from pathlib import Path

COLUMNS = [
    "step", "tick", "id", "name", "kind", "inventory_kg", "physics_mass", "com_local",
    "inertia_diag", "shape_mass", "shape_com", "current_mass", "shape_full", "tensor_tick",
]  # fmt: skip


def load(run: Path) -> dict:
    rows = {}
    for line in (run / "steps.tsv").read_text().splitlines():
        row = dict(zip(COLUMNS, line.split("\t")))
        rows[(row["step"], row["id"])] = row
    return rows


def main():
    off, on = load(Path(sys.argv[1])), load(Path(sys.argv[2]))
    compared = skipped = 0
    diffs = []
    for key in sorted(off.keys() & on.keys()):
        a, b = off[key], on[key]
        if a["inventory_kg"] != b["inventory_kg"] or a["kind"] != b["kind"]:
            skipped += 1
            continue
        compared += 1
        for column in COLUMNS[5:]:
            if a[column] != b[column]:
                diff = f"{key[0]:<20} {a['name'][:32]:<32} {a['kind']:<6} {column}: off {a[column]} on {b[column]}"
                diffs.append(diff)
    print(f"rows compared {compared}, skipped (inventories differ) {skipped}")
    print(f"differences {len(diffs)}")
    for d in diffs:
        print("  " + d)
    print("PASS" if not diffs else "FAIL")
    return 1 if diffs else 0


if __name__ == "__main__":
    sys.exit(main())
