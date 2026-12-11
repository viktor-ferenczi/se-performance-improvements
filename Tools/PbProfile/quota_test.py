"""SE-1370 test: the Performance plugin's per-player PB time quota (ScriptPlayerQuota) on an isolated
Magnetar server.

    PB_SLOT=<slot> python3 quota_test.py [--cases gate,report,hard,soft,defaults,firstrun,firstheavy,proxies] <PbSchedulerTest world zip>

The world is the PB scheduler test world (testing/windows-test-kits/tm-1460-pb-counter/worlds in
the workspace): 36 PBs of one player, each sorting a list every tick, about 1.5 ms a run on
Linux, so the player's PBs run about 54 ms a frame. Each case loads it for 600 frames:

    gate      Enforce with 0.1 ms limits but FixScriptCounter off: the quota stays off, no PB is turned off
    report    Report with 0.1 ms limits: no PB is turned off, the "would turn off" line is logged
    hard      Enforce, hard limit 0.1 ms: every PB is turned off in the first frame
    soft      Enforce, soft limit 0.1 ms, hard 1000 ms: every PB is turned off, one per 3 frames
    defaults  Enforce at the default quota limits (10 ms soft, 100 ms hard): the longest running PBs
              are turned off until the rest fit about 10 ms, the turned off ones say why in their
              detailed info
    firstrun  Enforce at the default quota limits, the PBs given a script whose first run takes 11 ms and
              every later one a fraction of a millisecond, all recompiled at frame 300 (SE-2391). The 36
              first runs fall in one frame, 400 ms in all, but only what each spends over the 10 ms soft
              limit is counted, about 50 ms, so no PB is turned off. At 15 ms a first run the counted
              part would be 190 ms, over the hard limit: a frame of 540 ms the quota should catch.
              The first runs after the world load are no test, as they come before the plugin's updates.
    firstheavy  As firstrun, but every first run takes 80 ms: 70 ms of each is counted, so the player's
              first runs still add up and a PB is turned off
    proxies   Enforce, hard limit 50 ms, FixScriptProxies turned on and the PBs recompiled at frame 300
              (SE-2257). In its 3rd run each script lists its grid's blocks and reads their names, so
              the plugin makes the proxy types of the game classes the scripts meet first, about 75 ms
              in that frame, most of it in the first PB's run. That is the plugin's one-off cost per
              class and process, not counted, so no PB is turned off.

Prints PASS and FAIL lines and exits 1 on any FAIL. Needs rig.py next to it.
"""

import csv
import os
import re
import shutil
import subprocess
import sys
import zipfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
HOME = Path.home()

PB_COUNT = 36
FRAMES = 600
COUNTER = ["--option", "FixScriptCounter=true"]
TINY = ["--option", "ScriptPlayerSoftLimitMs=0.1", "--option", "ScriptPlayerHardLimitMs=0.1"]

CASES = {
    "gate": ["--option", "ScriptPlayerQuota=Enforce", *TINY],
    "report": [*COUNTER, "--option", "ScriptPlayerQuota=Report", *TINY],
    "hard": [
        *COUNTER,
        *("--option", "ScriptPlayerQuota=Enforce"),
        *("--option", "ScriptPlayerSoftLimitMs=100", "--option", "ScriptPlayerHardLimitMs=0.1"),
    ],
    "soft": [
        *COUNTER,
        *("--option", "ScriptPlayerQuota=Enforce"),
        *("--option", "ScriptPlayerSoftLimitMs=0.1", "--option", "ScriptPlayerHardLimitMs=1000"),
    ],
    # The per-PB soft limit (10 ms in 3 runs) would stop scripts after a stall, so it is raised here
    "defaults": [*COUNTER, "--option", "ScriptPlayerQuota=Enforce", "--option", "ScriptSoftLimitMs=100"],
    "firstrun": [*COUNTER, "--option", "ScriptPlayerQuota=Enforce"],
    "firstheavy": [*COUNTER, "--option", "ScriptPlayerQuota=Enforce"],
    "proxies": [*COUNTER, "--option", "ScriptPlayerQuota=Enforce", "--option", "ScriptPlayerHardLimitMs=50"],
}

# Milliseconds the first run of FIRST_RUN_PROGRAM takes in the cases that use it
FIRST_RUN_MS = {"firstrun": 11, "firstheavy": 80}

# SE-2257: proxies for the scripts made after frame 300, which meet the game's block classes in their 3rd run
PROXIES_PROGRAM = (
    "List<IMyTerminalBlock> blocks = new List<IMyTerminalBlock>(); int runs = 0; int chars = 0; "
    "public Program() { Runtime.UpdateFrequency = UpdateFrequency.Update1; } "
    "public void Main(string argument) { if (++runs == 3) { GridTerminalSystem.GetBlocks(blocks); "
    'foreach (var block in blocks) { chars += block.CustomName.Length; } } Echo("run " + runs); }'
)

PROBE_STEPS = {
    **{case: "300:recompile" for case in FIRST_RUN_MS},
    "proxies": "300:FixScriptProxies=true;301:recompile",
}

# SE-2391: a first run that does one-off work (a timed loop standing in for the JIT and a script's setup),
# then cheap runs
FIRST_RUN_PROGRAM = (
    "List<int> list = new List<int>(); int runs = 0; "
    "public Program() { for (int i = 0; i < 2000; i++) { list.Add(i); } Runtime.UpdateFrequency = UpdateFrequency.Update1; } "
    "public void Main(string argument) { if (++runs == 1) { var start = DateTime.UtcNow; "
    'while ((DateTime.UtcNow - start).TotalMilliseconds < FIRST_RUN_MS) { list.Reverse(); list.Sort(); } } Echo("run " + runs); }'
)

TURNED_OFF = re.compile(r"PB player quota turned off PB .*?\((\d+)\) on .*\(tick (\d+)\)")


def read_tsv(path: Path) -> list[dict]:
    with open(path, newline="") as f:
        return list(csv.DictReader(f, delimiter="\t"))


def check(results: list[bool], ok: bool, text: str) -> None:
    results.append(ok)
    print(f"{'PASS' if ok else 'FAIL'} {text}", flush=True)


def program_world(world: Path, program: str) -> Path:
    """The world with every PB's program replaced"""
    copy = world.with_name("PbProgramTest")
    shutil.rmtree(copy, ignore_errors=True)
    shutil.copytree(world, copy)
    sector = copy / "SANDBOX_0_0_0_.sbs"
    text = sector.read_text(encoding="utf-8-sig")
    program = program.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
    text, count = re.subn(r"<Program>.*?</Program>", lambda _: f"<Program>{program}</Program>", text, flags=re.S)
    if count != PB_COUNT:
        sys.exit(f"{sector}: {count} programs, expected {PB_COUNT}")
    sector.write_text(text, encoding="utf-8")
    return copy


def case_world(world: Path, case: str) -> Path:
    if case in FIRST_RUN_MS:
        return program_world(world, FIRST_RUN_PROGRAM.replace("FIRST_RUN_MS", str(FIRST_RUN_MS[case])))
    if case == "proxies":
        return program_world(world, PROXIES_PROGRAM)
    return world


def run_case(task: str, world: Path, case: str) -> Path:
    env = dict(os.environ)
    if case in PROBE_STEPS:
        env["PB_PROBE_STEPS"] = PROBE_STEPS[case]
    subprocess.run(
        [sys.executable, str(HERE / "rig.py"), str(world), "--performance", "--ram", "4"]
        + ["--warmup", "0", "--frames", str(FRAMES), *CASES[case]],
        check=True,
        stdout=subprocess.DEVNULL,
        env=env,
    )
    root = HOME / f".se-test/{task}-ds0"
    logs = HOME / f".se-test/{task}-quota-test/{case}"
    shutil.rmtree(logs, ignore_errors=True)
    logs.mkdir(parents=True)
    for log in [root / "server.log", root / "magnetar/info.log", *root.glob("data/*.log"), *root.glob("probe/*")]:
        if log.is_file():
            shutil.copy(log, logs)
    return logs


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

    results: list[bool] = []
    for case in cases:
        logs = run_case(task, case_world(world, case), case)
        pbs = [r for r in read_tsv(logs / "pbs.tsv") if r["name"].startswith("PBTEST load")]
        off = [r for r in pbs if r["enabled"] != "True"]
        text = "\n".join(p.read_text(errors="replace") for p in logs.glob("*.log"))
        lines = text.splitlines()
        turned = [(int(m.group(1)), int(m.group(2))) for m in map(TURNED_OFF.search, lines) if m]
        ticks = sorted(t for _, t in turned)
        gaps = [b - a for a, b in zip(ticks, ticks[1:])]
        would = [ln for ln in lines if "PB player quota would turn off" in ln]
        errors = [ln for ln in lines if "Performance" in ln and ("Critical:" in ln or "Error:" in ln)]
        print(
            f"== {case}: {len(pbs)} test PBs, {len(off)} turned off, {len(turned)} turn-off lines, "
            f"tick gaps {min(gaps, default=0)}..{max(gaps, default=0)}, {len(would)} report lines",
            flush=True,
        )
        check(results, len(pbs) == PB_COUNT, f"{case}: all {PB_COUNT} test PBs found ({len(pbs)})")
        check(results, not errors, f"{case}: no Performance errors {errors[:1]}")
        stopped = [r for r in pbs if r["instance"] != "True"]
        check(results, not stopped, f"{case}: no script stopped, turning off keeps the script ({len(stopped)})")

        if case in ("gate", "report", "firstrun", "proxies"):
            check(results, not off and not turned, f"{case}: no PB turned off ({len(off)})")
            if case == "report":
                check(results, bool(would), f"{case}: report line logged: {would[:1]}")
            else:
                check(results, not would, f"{case}: no report line")
            continue

        why = [r for r in off if "Turned off by the server" in r["info"]]
        check(results, len(why) == len(off), f"{case}: every turned off PB says why ({len(why)} of {len(off)})")
        check(results, len(turned) == len(off), f"{case}: one log line per turned off PB ({len(turned)})")
        soft = [ln for ln in lines if TURNED_OFF.search(ln) and "frames in a row" in ln]
        if case == "hard":
            check(results, len(off) == PB_COUNT, f"{case}: every PB turned off ({len(off)})")
            check(results, max(gaps, default=0) == 0, f"{case}: all in one frame (max gap {max(gaps, default=None)})")
        elif case == "firstheavy":
            check(results, bool(off), f"{case}: the heavy first runs turned PBs off ({len(off)})")
        elif case == "soft":
            check(results, len(off) == PB_COUNT, f"{case}: every PB turned off ({len(off)})")
            check(
                results,
                min(gaps, default=3) >= 3,
                f"{case}: one PB per 3 frames at most (min gap {min(gaps, default=None)})",
            )
        else:
            # About 1.5 ms a PB: the 10 ms soft limit leaves a handful running
            on = PB_COUNT - len(off)
            check(results, 2 <= on <= 12, f"{case}: {on} PBs left running, about 10 ms worth")
            check(
                results, len(soft) == len(turned), f"{case}: only the soft limit acted ({len(soft)} of {len(turned)})"
            )
            check(
                results,
                min(gaps, default=3) >= 3,
                f"{case}: one PB per 3 frames at most (min gap {min(gaps, default=None)})",
            )

    failed = not all(results)
    print("== RESULT", "FAIL" if failed else "PASS")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
