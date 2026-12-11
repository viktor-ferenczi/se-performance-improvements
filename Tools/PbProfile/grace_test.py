"""SE-2665 test: the Performance plugin's run limit for the first runs of a script the server loaded
(ScriptWakeRunLimitMs) on an isolated Magnetar server.

    PB_SLOT=<slot> python3 grace_test.py [--cases grace,recompile,steady,off] <PbSchedulerTest world zip>

The world is the PB scheduler test world of quota_test.py with every one of its 36 PBs given a script
whose first SETUP_RUNS runs each take RUN_MS (150 ms), then a fraction of a millisecond, like a script
that sets itself up over a few runs. The run limit is 100 ms (ScriptRunLimitMs), the grace limit 500 ms
(ScriptWakeRunLimitMs, its default), the scheduler is on, the per-player quota on Enforce at its default
limits (10 ms soft, 100 ms hard) and the soft limit at its default 10 ms in 3 runs in a row. Each case
loads it for FRAMES frames:

    grace      the world load, then at frame 600 every PB grid is closed and added again with new entity
               ids, as a paste does (the server's new instances, like a wake or handover). No script is
               stopped, no PB turned off, and no frame has more than one run over 100 ms.
    recompile  as grace, but every PB is recompiled at frame 600, as the player's Recompile button does:
               no grace, so every script is stopped in its first setup run, each stop logged
    steady     every run takes RUN_MS: every script is stopped after its grace runs, each stop logged
    off        ScriptWakeRunLimitMs at the run limit (off), no step: every script is stopped in its setup
               after the world load, as before SE-2665

Prints PASS and FAIL lines and exits 1 on any FAIL. Needs rig.py and quota_test.py next to it.
"""

import os
import re
import shutil
import sys
import zipfile
from collections import Counter
from pathlib import Path

from quota_test import HOME, PB_COUNT, check, program_world, read_tsv, run_case

import quota_test

FRAMES = 1500
RUN_MS = 150
SETUP_RUNS = 3
LIMIT_US = 100_000
GRACE_RUNS = 10

BASE = [
    *("--option", "FixScriptCounter=true", "--option", "FixScriptScheduler=true"),
    *("--option", "ScriptPlayerQuota=Enforce", "--option", "ScriptRunLimitMs=100"),
]
CASES = {
    "grace": BASE,
    "recompile": BASE,
    "steady": BASE,
    "off": [*BASE, "--option", "ScriptWakeRunLimitMs=100"],
}
STEPS = {"grace": "600:reload", "recompile": "600:recompile"}

# Each heavy run is a timed loop of BCL sorts of a large list: few counted instructions, so the 50000
# instruction limit does not end it first
PROGRAM = (
    "List<int> list = new List<int>(); int runs = 0; "
    "public Program() { for (int i = 0; i < 20000; i++) { list.Add(i); } Runtime.UpdateFrequency = UpdateFrequency.Update1; } "
    "public void Main(string argument) { if (++runs <= HEAVY_RUNS) { var start = DateTime.UtcNow; "
    'while ((DateTime.UtcNow - start).TotalMilliseconds < RUN_MS) { list.Reverse(); list.Sort(); } } Echo("run " + runs); }'
)

STOPPED = re.compile(
    r"PB run limit stopped PB .*?\((\d+)\) on .*the run took ([\d.]+) ms, over the ([\d.]+) ms limit per run"
)
TURNED_OFF = re.compile(r"PB player quota turned off PB")


def world_for(world: Path, case: str) -> Path:
    heavy = "int.MaxValue" if case == "steady" else str(SETUP_RUNS)
    return program_world(world, PROGRAM.replace("HEAVY_RUNS", heavy).replace("RUN_MS", str(RUN_MS)))


def main() -> int:
    args = sys.argv[1:]
    cases = list(CASES)
    if args[:1] == ["--cases"]:
        cases, args = args[1].split(","), args[2:]
    if len(args) != 1:
        sys.exit(__doc__)
    slot = int(os.environ["PB_SLOT"])
    task = (HOME / f".se-test/slots/{slot}/owner").read_text().strip()
    base = HOME / f".se-test/{task}-quota-test"
    shutil.rmtree(base / "PbSchedulerTest", ignore_errors=True)
    base.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(args[0]) as z:
        z.extractall(base)
    world = base / "PbSchedulerTest"

    # run_case takes the options and the probe steps from quota_test's tables
    quota_test.CASES.update(CASES)
    quota_test.PROBE_STEPS.update(STEPS)
    quota_test.FRAMES = FRAMES

    results: list[bool] = []
    for case in cases:
        logs = run_case(task, world_for(world, case), case)
        pbs = [r for r in read_tsv(logs / "pbs.tsv") if r["name"].startswith("PBTEST load")]
        ids = {r["pb"] for r in pbs}
        stopped = [r for r in pbs if r["instance"] != "True"]
        off = [r for r in pbs if r["enabled"] != "True"]
        runs = [r for r in read_tsv(logs / "runs.tsv") if r["depth"] == "0"]
        over = [r for r in runs if float(r["total_us"]) > LIMIT_US]
        per_frame = Counter(int(r["frame"]) for r in over)
        heavy = Counter(r["pb"] for r in over if r["pb"] in ids)
        text = "\n".join(p.read_text(errors="replace") for p in logs.glob("*.log"))
        lines = text.splitlines()
        stops = [m for m in map(STOPPED.search, lines) if m]
        turned = [ln for ln in lines if TURNED_OFF.search(ln)]
        errors = [ln for ln in lines if "Performance" in ln and ("Critical:" in ln or "Error:" in ln)]
        steps = [ln for ln in lines if "step at frame" in ln]
        print(
            f"== {case}: {len(pbs)} test PBs, {len(stopped)} stopped, {len(off)} turned off, {len(over)} runs over "
            f"100 ms, at most {max(per_frame.values(), default=0)} in a frame, {len(stops)} stop lines, "
            f"heavy runs per PB {min(heavy.values(), default=0)}..{max(heavy.values(), default=0)}, steps {steps}",
            flush=True,
        )
        for m in stops[:2]:
            print(f"   {m.group(0)}")
        check(results, len(pbs) == PB_COUNT, f"{case}: all {PB_COUNT} test PBs found ({len(pbs)})")
        check(results, not errors, f"{case}: no Performance errors {errors[:1]}")
        check(results, len(stops) == len(stopped), f"{case}: one log line per stopped script ({len(stops)})")
        if case in STEPS:
            check(results, any("FAILED" not in s for s in steps), f"{case}: the frame 600 step ran")

        if case == "grace":
            check(results, not stopped, f"{case}: no script stopped ({len(stopped)})")
            # A run stopped without grace is over the quota's 100 ms too, so only here none may be turned off
            check(results, not turned, f"{case}: no PB turned off by the quota ({len(turned)})")
            # The new instances' setups after the reload, 3 heavy runs each
            after = [r for r in over if int(r["frame"]) >= 600]
            check(
                results,
                len(after) >= PB_COUNT * SETUP_RUNS,
                f"{case}: the setups after the reload ran heavy ({len(after)})",
            )
            check(results, max(per_frame.values(), default=0) <= 1, f"{case}: one run over 100 ms per frame at most")
            slowest = max((float(r["total_us"]) for r in over), default=0)
            check(
                results, slowest < 500_000, f"{case}: every run under the 500 ms grace limit ({slowest / 1000:.0f} ms)"
            )
        elif case in ("recompile", "off"):
            check(results, len(stopped) == PB_COUNT, f"{case}: every script stopped ({len(stopped)})")
            limits = {m.group(3) for m in stops}
            check(results, limits == {"100"}, f"{case}: stopped at the 100 ms limit ({limits})")
            check(results, all("loaded script" not in m.group(0) for m in stops), f"{case}: no stop during grace")
            # recompile: the world load's setups had grace and passed before frame 600
            if case == "recompile":
                early = [r for r in over if int(r["frame"]) < 600 and r["result"] != "None"]
                check(results, not early, f"{case}: nothing stopped before the recompile ({len(early)})")
        elif case == "steady":
            check(results, len(stopped) == PB_COUNT, f"{case}: every script stopped ({len(stopped)})")
            # The constructor is one of the grace runs; the stopped run is over the limit too
            check(
                results,
                all(2 <= heavy[i] <= GRACE_RUNS for i in ids),
                f"{case}: each stopped after its grace runs ({sorted(set(heavy.values()))})",
            )
            check(results, max(per_frame.values(), default=0) <= 1, f"{case}: one run over 100 ms per frame at most")

    failed = not all(results)
    print("== RESULT", "FAIL" if failed else "PASS")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
