"""A/B timing of Performance's FixPendingStateSync (SE-2602) on a DS with headless clients.

SSS_SLOT=<slot> python3 ab.py WORLD_DIR [--runs 5] [--cycles 3] [--cpus 0-7] [--clients 6]

WORLD_DIR is Conveyor Test Heavy (its base, "Test Platform 1", is at 13,2,13). Each run restarts
the server (ds.sh, this checkout's Performance) with the option off or on,
alternating, starts the clients again (clients.sh, which hang when the server they joined goes away) and
waits for them to spawn, then does
--cycles arrivals: all clients go 20 km away until the server has dropped the base for them,
then all teleport next to the base at once. The tick probe's 10 s lines after each arrival
give SendUpdate and FilterStateSync ms per tick until the clients have every object, and the
time that took. Prints one line per run and min/median per option.

With PROBE_CHECK=1 PROBE_CHECK_EVERY=1 in the environment (functional runs, not timing) the probe
checks every tick for dirty state groups that are in no queue, and each arrival also reports
the worst check (lost_max) and how many of those FixPendingStateSync held back (held_max).
--options on runs only the option on, for repeated checks of it."""

import argparse
import json
import re
import statistics
import subprocess
import sys
import time
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
import rig

TICK = rig.TICK_LOG
BASE = (13.0, 2.0, 13.0)  # Test Platform 1 of Conveyor Test Heavy
FAR = (20000.0, 0.0, 0.0)

ap = argparse.ArgumentParser()
ap.add_argument("--runs", type=int, default=5, help="runs per option")
ap.add_argument("--cycles", type=int, default=3, help="arrivals per run")
ap.add_argument("world")
ap.add_argument("--cpus", default="0-7", help="server cores (taskset)")
ap.add_argument("--clients", type=int, default=6)
ap.add_argument("--options", choices=("both", "on", "off"), default="both")
ap.add_argument("--out", default=str(rig.ROOT / "ab.jsonl"))
a = ap.parse_args()

apis = [rig.api(i) for i in range(a.clients)]
DS = rig.HERE / "ds.sh"
CLIENTS = rig.HERE / "clients.sh"
# run-test.sh, not run-bench.sh: the clients are game processes too. Timing runs need a host
# with nothing else running instead.
WRAP = rig.RUNTEST


def sh(cmd, **env):
    e = " ".join(f"{k}={v}" for k, v in env.items())
    return subprocess.run(f"{e} {cmd}", shell=True, check=True, capture_output=True, text=True).stdout


def probe_lines():
    return [l for l in TICK.read_text().splitlines() if "filter_ms=" in l] if TICK.exists() else []


def parse(line):
    f = dict(re.findall(r"([a-z_/0-9]+)=([0-9.]+)", line))
    pend = sum(int(p) for p in re.findall(r"pend=(\d+)", line))
    reps = [int(r) for r in re.findall(r"reps=(\d+)", line)]
    lost = sum(int(n) for n in re.findall(r" lost=(\d+)", line))
    return dict(su=float(f["sendupdate_ms"]), fi=float(f["filter_ms"]), mean=float(f["mean_ms"]), ups=float(f["ups"]), pend=pend, reps=reps,
                lost=max(lost, int(f.get("lost_max", 0))), held=int(f.get("held_max", 0)))


def wait_probe(pred, timeout, what):
    """Waits for a new probe line that satisfies pred"""
    seen = len(probe_lines())
    end = time.monotonic() + timeout
    while time.monotonic() < end:
        lines = probe_lines()
        for line in lines[seen:]:
            if pred(parse(line)):
                return
        seen = len(lines)
        time.sleep(2)
    raise TimeoutError(what)


def alive():
    """Respawns the clients that died, all at once"""
    with ThreadPoolExecutor(len(apis)) as pool:
        if not all(pool.map(rig.spawn, apis)):
            raise TimeoutError("no character")


def teleport_all(center, spread):
    for i, api in enumerate(apis):
        api.character_teleport(center[0] + spread * (i - a.clients / 2), center[1] + 40, center[2] + spread)


def run(option):
    sh(f"{CLIENTS} stop")
    sh(f"{DS} stop")
    sh(f"{WRAP} se1 8 -- {DS} start {a.world}", PSS=1 if option else 0, CPUS=a.cpus)
    sh(f"{DS} wait 1500")
    sh(f"{CLIENTS} start {a.clients}")
    alive()
    # they may spawn anywhere: bring them to the base, wait until they have it, then start
    # the cycles from far away
    teleport_all(BASE, 15)
    wait_probe(lambda p: p["pend"] < 100 and min(p["reps"] or [0]) > 10000, 900, "initial base")
    cycles = []
    for _ in range(a.cycles):
        alive()
        teleport_all(FAR, 50)
        wait_probe(lambda p: max(p["reps"] or [0]) < 1000, 300, "base dropped")
        alive()
        teleport_all(BASE, 15)
        t0 = time.monotonic()
        start = len(probe_lines())
        wait_probe(lambda p: p["pend"] < 100 and min(p["reps"] or [0]) > 10000, 600, "base streamed")
        settle = time.monotonic() - t0
        # the windows from the arrival up to and including the settled one
        win = [parse(l) for l in probe_lines()[start:]]
        cycles.append(dict(settle_s=round(settle, 1), su=statistics.mean(w["su"] for w in win), fi=statistics.mean(w["fi"] for w in win),
                           mean=statistics.mean(w["mean"] for w in win), min_ups=min(w["ups"] for w in win), windows=len(win),
                           lost_max=max(w["lost"] for w in win), held_max=max(w["held"] for w in win)))
    sh(f"{CLIENTS} stop")
    sh(f"{DS} stop")
    return cycles


results = {False: [], True: []}
with open(a.out, "a") as out:
    for i in range(a.runs):
        for option in {"both": (False, True), "on": (True,), "off": (False,)}[a.options]:
            try:
                cycles = run(option)
            except TimeoutError as e:
                # once more if something else stopped the server under the run
                if sh(f"{DS} status").startswith("running"):
                    raise
                print(f"run {i} {'on ' if option else 'off'}: the server stopped during the run ({e}), again", flush=True)
                cycles = run(option)
            for c in cycles:
                results[option].append(c)
                out.write(json.dumps(dict(option=option, run=i, **c)) + "\n")
                out.flush()
            print(f"run {i} {'on ' if option else 'off'} " + " | ".join(
                f"sendupdate {c['su']:.2f} filter {c['fi']:.2f} ms/tick, settle {c['settle_s']} s, min ups {c['min_ups']}, lost {c['lost_max']} held {c['held_max']}" for c in cycles), flush=True)

print("\nms per tick from arrival to settled, per arrival (min / median)")
for option in (False, True):
    r = results[option]
    if r:
        line = " ".join(f"{k} {min(c[k] for c in r):.2f}/{statistics.median(c[k] for c in r):.2f}" for k in ("su", "fi", "mean", "settle_s", "min_ups"))
        line += f" lost_max {max(c['lost_max'] for c in r)} held_max {max(c['held_max'] for c in r)}"
        print(f"{'on ' if option else 'off'} n={len(r)} {line}")
