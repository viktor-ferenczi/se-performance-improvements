"""SE-3031: does a different worker count of the game's task scheduler make the game faster?

Compares worker counts of ParallelTasks.PrioritizedScheduler, set with the prototype option
PERFORMANCE_SCHEDULER_WORKERS, on top of the client and server rig of Tools/JitProfile (Linux).

    python3 bench.py prepare --lifters DIR --conveyor DIR    # test copies of the worlds
    python3 bench.py plan [SCENE...]                         # runs and order, starts nothing
    BENCH_SLOTS=30 python3 bench.py series SCENE... --cpus LIST [--blocks 5]
    python3 bench.py summary SCENE...                        # table and verdict per scene
    python3 bench.py add SCENE ARM BLOCK --probe DIR --workers 4,4,4 --expect 4,4,4
                                                             # a run made by hand (Windows)
    python3 bench.py selftest

Scenes (SCENES below): voxel, lifters, join on a client, server-lifters, server-conveyor on one
server, cohost on eight servers at once. Clients need httpx (uv run --no-project --with httpx).

Arms: game-a and game-b are the game's own counts, the same setting measured twice; the
difference between them is the noise. The others are computed from the number of processors.
A block runs every arm once. The next block starts one arm later and goes the other way round,
so no arm always runs first or always follows the same one. A first run per scene warms the
caches and is thrown away.

Every run holds run-bench.sh's exclusive lock and gives it back at its end. `touch STOP` in the
results folder ends the series after the current run; starting it again continues where it was.

Each run checks that the counts applied: it counts the scheduler's threads in /proc by name. A
run with other counts, or a short one, fails and is not used; two failures in a row end the series.

BENCH_SLOTS   claimed test slots, comma separated (cohost needs eight), testing/parallel-test-work
BENCH_DIR     worlds and results (default ~/.se-test/<owner of the first slot>-bench)
The other paths are the rig's: MAGNETAR, DS64, DS_CFG, PULSAR, BIN64, REMOTE_REPO.
"""

import argparse
import csv
import json
import math
import os
import re
import shutil
import statistics
import subprocess
import sys
import time
from pathlib import Path

HOME = Path.home()
HERE = Path(__file__).resolve().parent
RIG = HERE.parent / "JitProfile/rig.py"
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
CONTENT = Path(
    os.environ.get(
        "SE_CONTENT", HOME / ".steam/steam/steamapps/common/SpaceEngineers/Content"
    )
)
SLOTS = [s for s in os.environ.get("BENCH_SLOTS", "").split(",") if s]
OPTION = "PERFORMANCE_SCHEDULER_WORKERS"
MAX_TOTAL = 56  # SchedulerWorkers.MaxTotal
TICKS_PER_SECOND = os.sysconf("SC_CLK_TCK") if hasattr(os, "sysconf") else 100

# Eight places in the Empty World (procedural asteroids, density 0.35, seed 0), 40 km or more
# apart, so every stop loads and meshes asteroids no earlier stop has seen
STOPS = [
    (x * 1000, y * 1000, z * 1000)
    for x, y, z in (
        (40, 0, 0), (80, 0, 0), (80, 40, 0), (40, 40, 40),
        (0, 40, 40), (-40, 40, 40), (-40, 0, 40), (-40, -40, 0),
    )  # fmt: skip
]
WARMUP = 60  # seconds after the world is ready that no metric uses
STOP_SECONDS = 20

# metric: (smallest gain that counts, as a share, and in the metric's own unit)
FRAME = {"update_ms": (0.05, 0.3)}
P99 = {"update_p99_ms": (0.10, 1.0)}
DRAW = {"draw_ms": (0.05, 0.3), "draw_p99_ms": (0.10, 1.0)}
LOAD = {"load_s": (0.10, 1.0)}
SCENES = {
    "voxel": {
        "mode": "client", "world": "asteroids", "ram": 6,
        "seconds": WARMUP + STOP_SECONDS * len(STOPS) + 5,
        "metrics": {"backlog_s": (0.15, 0.5), **FRAME, **P99, **DRAW},
    },
    "lifters": {
        "mode": "client", "world": "lifters", "ram": 7, "seconds": WARMUP + 120,
        "metrics": {**FRAME, **P99, **DRAW, **LOAD},
    },
    "join": {
        "mode": "stream", "world": "conveyor", "ram": 7, "seconds": WARMUP + 30,
        "metrics": {**LOAD, **FRAME},
    },
    "server-lifters": {
        "mode": "server", "world": "lifters", "ram": 5, "seconds": WARMUP + 120,
        "metrics": {**FRAME, **P99, **LOAD},
    },
    "server-conveyor": {
        "mode": "server", "world": "conveyor", "ram": 5, "seconds": WARMUP + 120,
        "metrics": {**FRAME, **P99, **LOAD},
    },
    # As many servers as the live cluster has nodes, with its Havok setting (4 workers each)
    "cohost": {
        "mode": "server", "world": "conveyor", "ram": 5, "seconds": WARMUP + 240, "servers": 8,
        "options": ["HavokThreadCountMode=Manual", "HavokThreadCount=4"],
        "metrics": {**FRAME, **P99, **LOAD},
    },
}  # fmt: skip
# Shown in the table, never part of the verdict
INFO = [
    "parallel_ms",
    "cores",
    "cores_highest",
    "cores_normal",
    "cores_lowest",
    "rss_gib",
]
GROUPS = {"Parallel Highes": 0, "Parallel Normal": 1, "Parallel Lowest": 2}
NAMES = ["cores_highest", "cores_normal", "cores_lowest"]


def game_counts(processors: int) -> list[int]:
    """MySandboxGame.InitMultithreading on .NET 10, where every processor counts as a core"""
    n = max(min(processors, 16) // 2, 1)
    return [n, n, 2 * n]


def arms(scene: str, processors: int) -> dict[str, list[int] | None]:
    """Counts per arm, None for the game's own"""
    low = game_counts(processors)[2]
    # The game's counts on .NET Framework with an AMD CPU of processors/2 cores with SMT
    legacy = [max(min(processors // 2, 16) // 2, 1)] * 3
    wide = min(processors - 2, (MAX_TOTAL - low) // 2)
    result = {
        "game-a": None,
        "legacy": legacy,
        "wide": [wide, wide, low],
        "game-b": None,
    }
    if scene == "cohost":
        # Eight servers fight over the processors already; look the other way
        result = {"game-a": None, "legacy": legacy, "narrow": [2, 2, 2], "game-b": None}
    return result


def order(names: list[str], block: int) -> list[str]:
    turned = names[block % len(names) :] + names[: block % len(names)]
    return turned[::-1] if block % 2 else turned


def percentile(values: list[float], share: float) -> float:
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(len(ordered) * share))]


def table(path: Path) -> list[dict[str, float]]:
    if not path.exists():
        return []
    with open(path) as f:
        return [
            {k: float(v) for k, v in row.items()}
            for row in csv.DictReader(f, delimiter="\t")
            if None not in row.values()
        ]


def probe_metrics(probe: Path, start: float, end: float, tour: bool) -> dict:
    """The metrics of one game's probe folder between two times in seconds after world ready"""
    ticks = [r for r in table(probe / "sched.tsv") if start <= r["t_s"] < end]
    frames = [
        r["draw_ms"] for r in table(probe / "render.tsv") if start <= r["t_s"] < end
    ]
    load = table(probe / "load.tsv")
    if not ticks or ticks[-1]["t_s"] < end - 5:
        raise ValueError(f"{probe}: no update times up to {end:.0f} s")
    updates = [r["update_ms"] for r in ticks]
    result = {
        "load_s": load[0]["load_s"],
        "update_ms": statistics.fmean(updates),
        "update_p99_ms": percentile(updates, 0.99),
        "parallel_ms": statistics.fmean(r["parallel_ms"] for r in ticks),
    }
    if frames:
        result["draw_ms"] = statistics.fmean(frames)
        result["draw_p99_ms"] = percentile(frames, 0.99)
    if tour:
        # Seconds with voxel jobs still waiting at the end of the update, mean over the stops
        backlog = {n: 0.0 for n in range(1, len(STOPS) + 1)}
        for previous, tick in zip(ticks, ticks[1:]):
            if tick["pending"] > 0 and tick["stop"] in backlog:
                backlog[tick["stop"]] += tick["t_s"] - previous["t_s"]
        empty = [n for n, seconds in backlog.items() if seconds == 0]
        if len(empty) > 1:
            raise ValueError(f"{probe}: no voxel jobs at stops {empty}")
        result["backlog_s"] = statistics.fmean(backlog.values())
    return result


def threads(pid: int) -> dict[str, tuple[int, float]]:
    """Threads and CPU seconds per thread name"""
    result: dict[str, tuple[int, float]] = {}
    for task in Path(f"/proc/{pid}/task").iterdir():
        try:
            stat = (task / "stat").read_text()
        except OSError:
            continue
        name = stat[stat.index("(") + 1 : stat.rindex(")")]
        fields = stat[stat.rindex(")") + 2 :].split()
        count, cpu = result.get(name, (0, 0.0))
        cpu += (int(fields[11]) + int(fields[12])) / TICKS_PER_SECOND
        result[name] = (count + 1, cpu)
    return result


def workers(sample: dict[str, tuple[int, float]]) -> list[int]:
    return [sample.get(name, (0, 0.0))[0] for name in GROUPS]


def game_folder(slot: str, mode: str) -> tuple[str, Path]:
    """What marks the measured game's command line, and its probe folder"""
    root = (
        HOME / ".se-test" / (HOME / f".se-test/slots/{slot}/owner").read_text().strip()
    )
    if mode == "server":
        return f"{root}-ds0/magnetar", Path(f"{root}-ds0/probe")
    return f"{root}-c0-data", Path(f"{root}-c0-data/probe")


def find_game(marker: str) -> int | None:
    """The process with the scheduler's threads; the launcher scripts name the folder too"""
    for proc in Path("/proc").iterdir():
        try:
            if (
                proc.name.isdigit()
                and marker.encode() in (proc / "cmdline").read_bytes()
                and sum(workers(threads(int(proc.name))))
            ):
                return int(proc.name)
        except OSError:
            pass
    return None


def one(scene: str, arm: str, cpus: str, out: Path) -> dict:
    """One run, under a lock the caller holds"""
    spec = SCENES[scene]
    processors = len(cpu_list(cpus))
    counts = arms(scene, processors)[arm]
    expect = counts or game_counts(processors)
    slots = SLOTS[: spec.get("servers", 1)]
    games = []
    for slot in slots:
        marker, probe = game_folder(slot, spec["mode"])
        shutil.rmtree(probe, ignore_errors=True)
        data = probe.parent / "data" if spec["mode"] == "server" else probe.parent
        data.mkdir(parents=True, exist_ok=True)
        # A client without this file starts a second, small scheduler first (PerformColdStart)
        (data / "ColdStart.txt").touch()
        env = {**os.environ, "JIT_SLOT": slot, "CLIENT_QUALITY": "high"}
        env.pop(OPTION, None)
        if counts:
            env[OPTION] = ",".join(map(str, counts))
        if scene == "voxel":
            env["SCHED_PROBE_STOPS"] = ";".join(" ".join(map(str, s)) for s in STOPS)
            env["SCHED_PROBE_FIRST_STOP"] = str(WARMUP)
            env["SCHED_PROBE_STOP_SECONDS"] = str(STOP_SECONDS)
        command = [
            sys.executable, str(RIG), spec["mode"], str(bench_dir() / "worlds" / spec["world"]),
            "--seconds", str(spec["seconds"]), "--performance", "--no-trace", "--locked",
            "--keep-method-list", "--keep-profile", "--cpus", cpus, "--ram", str(spec["ram"]),
            "--plugin", f"sched-probe={HERE / 'probe-plugin/SchedProbe.xml'}",
        ]  # fmt: skip
        for option in spec.get("options", []):
            command += ["--option", option]
        log = open(out / f"rig-{slot}.log", "w")
        rig = subprocess.Popen(command, env=env, stdout=log, stderr=subprocess.STDOUT)
        games.append(
            {"rig": rig, "marker": marker, "probe": probe, "pid": None, "samples": []}
        )

    ready = lambda game: (game["probe"] / "ready_epoch.txt").exists()
    while any(game["rig"].poll() is None for game in games):
        time.sleep(2)
        for game in games:
            if not ready(game) or game["rig"].poll() is not None:
                continue
            game["pid"] = game["pid"] or find_game(game["marker"])
            try:
                rss = re.search(
                    r"VmRSS:\s+(\d+)", Path(f"/proc/{game['pid']}/status").read_text()
                )
                sample = threads(game["pid"])
                game["samples"].append((time.time(), int(rss[1]) / 2**20, sample))
            except (OSError, TypeError):
                pass  # exiting, or not found yet

    epochs = []
    for game in games:
        if game["rig"].returncode != 0 or not ready(game):
            raise ValueError(f"rig failed, see {out}")
        epochs.append(float((game["probe"] / "ready_epoch.txt").read_text()))
    # Servers that share the host are measured only while all of them run
    begin, end = max(epochs) + WARMUP, min(epochs) + spec["seconds"]
    if end - begin < 25:
        raise ValueError("the servers' measured windows do not overlap")
    results = []
    for number, (game, epoch) in enumerate(zip(games, epochs)):
        keep = out / f"probe-{number}"
        shutil.copytree(game["probe"], keep, dirs_exist_ok=True)
        inside = [s for s in game["samples"] if begin <= s[0] <= end]
        if len(inside) < 2:
            raise ValueError("no thread samples in the measured window")
        found = workers(inside[0][2])
        if found != expect:
            raise ValueError(f"workers {found} instead of {expect}")
        metrics = probe_metrics(keep, begin - epoch, end - epoch, scene == "voxel")
        (first, _, before), (last, rss, after) = inside[0], inside[-1]
        used = lambda name: (
            after.get(name, (0, 0.0))[1] - before.get(name, (0, 0.0))[1]
        )
        for name, group in GROUPS.items():
            metrics[NAMES[group]] = used(name) / (last - first)
        metrics["cores"] = sum(used(name) for name in after) / (last - first)
        metrics["rss_gib"] = rss
        results.append(metrics)
    mean = {k: statistics.fmean(r[k] for r in results) for k in results[0]}
    return {"scene": scene, "arm": arm, "workers": expect, "metrics": mean}


def cpu_list(text: str) -> list[int]:
    cpus = []
    for part in text.split(","):
        first, _, last = part.partition("-")
        cpus += range(int(first), int(last or first) + 1)
    return cpus


def bench_dir() -> Path:
    if "BENCH_DIR" in os.environ:
        return Path(os.environ["BENCH_DIR"])
    if not SLOTS:
        sys.exit("set BENCH_SLOTS or BENCH_DIR")
    owner = (HOME / f".se-test/slots/{SLOTS[0]}/owner").read_text().strip()
    return HOME / f".se-test/{owner}-bench"


def run_file(scene: str, arm: str, block: int | str) -> Path:
    return bench_dir() / "runs" / scene / f"{block}-{arm}" / "run.json"


def series(args) -> int:
    failures = 0
    for scene in args.scenes:
        needed = SCENES[scene].get("servers", 1)
        if len(SLOTS) < needed:
            sys.exit(f"{scene} needs {needed} slots in BENCH_SLOTS")
        names = list(arms(scene, len(cpu_list(args.cpus))))
        runs = [("warm", names[0])]
        runs += [(b, a) for b in range(args.blocks) for a in order(names, b)]
        for block, arm in runs:
            result = run_file(scene, arm, block)
            if result.exists():
                continue
            if (bench_dir() / "STOP").exists():
                print("STOP file found, ending the series")
                return 2
            result.parent.mkdir(parents=True, exist_ok=True)
            started = time.monotonic()
            # Under run-bench.sh: alone with this game on the machine. The guard gets one
            # game's need here, the rig waits again for each game it starts.
            code = subprocess.run(
                [
                    str(PARALLEL / "run-bench.sh"), "se1", str(SCENES[scene]["ram"]), "--",
                    sys.executable, str(HERE / "bench.py"), "one", scene, arm,
                    "--cpus", args.cpus, "--out", str(result.parent),
                ]
            ).returncode  # fmt: skip
            state = "PASS" if code == 0 and result.exists() else "FAIL"
            print(
                f"{state} {scene} {block}-{arm} {time.monotonic() - started:.0f} s",
                flush=True,
            )
            failures = failures + 1 if state == "FAIL" else 0
            if failures == 2:
                print("two failures in a row, ending the series")
                return 1
    return summary(args.scenes)


def compare(
    runs: dict[tuple[str, int], float], arm: str, gain: tuple[float, float]
) -> dict:
    """One metric, lower is better: an arm against the game's own setting, measured twice.

    The baseline is the mean of both game arms' minimums (medians), so every side takes its
    minimum from the same number of runs. Noise is the difference between them."""
    blocks = sorted(
        {b for _, b in runs}
        - {b for _, b in runs for a in ("game-a", "game-b", arm) if (a, b) not in runs}
    )
    side = lambda a: [runs[a, b] for b in blocks]
    share, absolute = gain
    result = {"blocks": len(blocks)}
    if not blocks:
        return {**result, "verdict": "no data"}
    ok = {-1: True, 1: True}
    quiet = True
    for name, pick in (("min", min), ("median", statistics.median)):
        a, b, value = pick(side("game-a")), pick(side("game-b")), pick(side(arm))
        base = (a + b) / 2
        noise, change = abs(a - b) / base, value / base - 1
        result.update({name: value, f"{name}_base": base})
        result.update({f"{name}_noise": noise, f"{name}_change": change})
        quiet &= noise <= share / 2
        for sign in ok:
            ok[sign] &= sign * change >= share and sign * (value - base) >= absolute
    wins = sum(
        runs[arm, b] < (runs["game-a", b] + runs["game-b", b]) / 2 for b in blocks
    )
    need = math.ceil(0.8 * len(blocks))
    result["wins"] = wins
    if len(blocks) < 5:
        result["verdict"] = "too few runs"
    elif not quiet:
        result["verdict"] = "too noisy"
    elif ok[-1] and wins >= need:
        result["verdict"] = "BETTER"
    elif ok[1] and len(blocks) - wins >= need:
        result["verdict"] = "WORSE"
    else:
        result["verdict"] = "same"
    return result


def scene_verdict(verdicts: list[str]) -> str:
    if "WORSE" in verdicts:
        return "NOT WORTH IT (something got worse)"
    if "BETTER" in verdicts:
        noisy = any(v not in ("same", "BETTER") for v in verdicts)
        return "WORTH IT" + (
            ", but harm not ruled out (a metric was too noisy)" if noisy else ""
        )
    if any(v != "same" for v in verdicts):
        return "NOT MEASURABLE (repeat with twice the blocks once)"
    return "NOT WORTH IT (no difference that counts)"


def summary(scenes: list[str]) -> int:
    for scene in scenes:
        loaded = [
            (json.loads(path.read_text()), path.parent.name.split("-")[0])
            for path in sorted((bench_dir() / "runs" / scene).glob("*/run.json"))
        ]
        loaded = [(run, int(block)) for run, block in loaded if block.isdigit()]
        counts = {run["arm"]: run["workers"] for run, _ in loaded}
        others = [a for a in counts if not a.startswith("game-")]
        print(f"\n## {scene}: game's own workers {counts.get('game-a')}\n")
        print(
            "| Workers | Metric | Game min | Min | Change | Noise | Game median | Median | Change | Noise | Better in | Verdict |"
        )
        print("|---|---|---|---|---|---|---|---|---|---|---|---|")
        for arm in others:
            verdicts = []
            for metric, gain in SCENES[scene]["metrics"].items():
                runs = {
                    (run["arm"], block): run["metrics"][metric]
                    for run, block in loaded
                    if metric in run["metrics"]
                }
                c = compare(runs, arm, gain)
                verdicts.append(c["verdict"])
                if not c["blocks"]:
                    print(f"| {arm} {counts[arm]} | {metric} | no data |")
                    continue
                cells = [
                    cell
                    for s in ("min", "median")
                    for cell in (
                        f"{c[f'{s}_base']:.2f}", f"{c[s]:.2f}",
                        f"{c[f'{s}_change']:+.1%}", f"{c[f'{s}_noise']:.1%}",
                    )
                ]  # fmt: skip
                print(
                    f"| {arm} {counts[arm]} | {metric} | {' | '.join(cells)} | {c['wins']}/{c['blocks']} | {c['verdict']} |"
                )
            print(f"\n{scene} {arm}: {scene_verdict(verdicts)}\n")
        print("Medians, for reference:")
        for arm in counts:
            values = []
            for name in INFO:
                found = [
                    r["metrics"][name]
                    for r, _ in loaded
                    if r["arm"] == arm and name in r["metrics"]
                ]
                if found:
                    values.append(f"{name} {statistics.median(found):.2f}")
            print(f"- {arm}: {', '.join(values)}")
    return 0


# Nothing random or periodic during the measured time
WORLD_SETTINGS = {
    "OnlineMode": "OFFLINE",
    "AutoSaveInMinutes": "0",
    "ExperimentalMode": "true",
    "TrashRemovalEnabled": "false",
    "EnableSunRotation": "false",
    "CargoShipsEnabled": "false",
    "EnableEncounters": "false",
    "EnableDrones": "false",
    "EnableWolfs": "false",
    "EnableSpiders": "false",
    "WeatherSystem": "false",
}


def prepare(args) -> int:
    sources = {
        "asteroids": CONTENT / "CustomWorlds/Empty World",
        "lifters": args.lifters,
        "conveyor": args.conveyor,
    }
    for name, source in sources.items():
        if source is None:
            continue
        target = bench_dir() / "worlds" / name
        shutil.rmtree(target, ignore_errors=True)
        shutil.copytree(source, target)
        for file in ("Sandbox.sbc", "Sandbox_config.sbc"):
            text = (target / file).read_text(encoding="utf-8")
            for key, value in WORLD_SETTINGS.items():
                text = re.sub(rf"\s*<{key}>[^<]*</{key}>", "", text)
                text = re.sub(
                    r"(<Settings\b[^>]*>)", rf"\1<{key}>{value}</{key}>", text
                )
            (target / file).write_text(text, encoding="utf-8")
        print(target)
    return 0


def add(args) -> int:
    """Files a run made by hand; the caller reads the worker counts from the game log"""
    found, expect = (
        [int(n) for n in text.split(",")] for text in (args.workers, args.expect)
    )
    if found != expect:
        print(f"FAIL workers {found} instead of {expect}")
        return 1
    seconds = SCENES[args.scene]["seconds"]
    metrics = probe_metrics(args.probe, WARMUP, seconds, args.scene == "voxel")
    result = run_file(args.scene, args.arm, args.block)
    result.parent.mkdir(parents=True, exist_ok=True)
    run = {"scene": args.scene, "arm": args.arm, "workers": found, "metrics": metrics}
    result.write_text(json.dumps(run, indent=1))
    print("PASS", result)
    return 0


def selftest() -> int:
    assert game_counts(16) == [8, 8, 16] and game_counts(12) == [6, 6, 12]
    assert game_counts(32) == [8, 8, 16] and game_counts(8) == [4, 4, 8]
    a = arms("voxel", 16)
    assert a["legacy"] == [4, 4, 4] and a["wide"] == [14, 14, 16]
    assert arms("voxel", 32)["wide"] == [20, 20, 16] and arms("voxel", 12)["wide"] == [
        10,
        10,
        12,
    ]
    names = list(a)
    places = [[order(names, b).index(n) for n in names] for b in range(4)]
    assert all(
        len(set(column)) > 1 for column in zip(*places)
    ), "an arm has a fixed place"
    assert cpu_list("0-3,12-13") == [0, 1, 2, 3, 12, 13]

    def case(change, noise=0.0, blocks=5, scale=20.0):
        runs = {}
        for b in range(blocks):
            drift = scale * (1 + 0.01 * (b % 3))
            runs["game-a", b], runs["game-b", b] = drift, drift * (1 + noise)
            runs["x", b] = drift * (1 + change)
        return compare(runs, "x", (0.05, 0.3))["verdict"]

    assert case(-0.10) == "BETTER" and case(0.10) == "WORSE"
    assert case(-0.03) == "same" and case(0.0) == "same"
    assert case(-0.10, noise=0.04) == "too noisy"
    assert case(-0.10, blocks=4) == "too few runs"
    assert case(-0.10, scale=2.0) == "same", "0.2 ms is too little to count"
    assert compare({}, "x", (0.05, 0.3))["verdict"] == "no data"
    assert scene_verdict(["BETTER", "same"]).startswith("WORTH")
    assert "harm" in scene_verdict(["BETTER", "too noisy"])
    assert scene_verdict(["BETTER", "WORSE"]).startswith("NOT WORTH")
    assert scene_verdict(["same", "too noisy"]).startswith("NOT MEASURABLE")
    assert scene_verdict(["same", "same"]).startswith("NOT WORTH")
    mine = threads(os.getpid())
    assert sum(count for count, _ in mine.values()) >= 1
    print("selftest PASS")
    return 0


def main() -> int:
    ap = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    sub = ap.add_subparsers(dest="command", required=True)
    p = sub.add_parser("prepare")
    p.add_argument("--lifters", type=Path)
    p.add_argument("--conveyor", type=Path)
    for name in ("plan", "series", "summary"):
        p = sub.add_parser(name)
        p.add_argument(
            "scenes", nargs="*" if name == "plan" else "+", choices=[*SCENES, []]
        )
        if name != "summary":
            p.add_argument("--cpus", required=name == "series", default="0-15")
            p.add_argument("--blocks", type=int, default=5)
    p = sub.add_parser("one")
    p.add_argument("scene", choices=SCENES)
    p.add_argument("arm")
    p.add_argument("--cpus", required=True)
    p.add_argument("--out", type=Path, required=True)
    p = sub.add_parser("add")
    p.add_argument("scene", choices=SCENES)
    p.add_argument("arm")
    p.add_argument("block", type=int)
    p.add_argument("--probe", type=Path, required=True)
    p.add_argument("--workers", required=True)
    p.add_argument("--expect", required=True)
    sub.add_parser("selftest")
    args = ap.parse_args()
    if args.command == "prepare":
        return prepare(args)
    if args.command == "plan":
        for scene in args.scenes or SCENES:
            table_ = arms(scene, len(cpu_list(args.cpus)))
            print(
                scene,
                {
                    n: c or game_counts(len(cpu_list(args.cpus)))
                    for n, c in table_.items()
                },
            )
            for block in range(args.blocks):
                print("  block", block, " ".join(order(list(table_), block)))
        return 0
    if args.command == "series":
        return series(args)
    if args.command == "summary":
        return summary(args.scenes)
    if args.command == "add":
        return add(args)
    if args.command == "selftest":
        return selftest()
    try:
        result = one(args.scene, args.arm, args.cpus, args.out)
    except ValueError as e:
        print(f"FAIL {args.scene} {args.arm}: {e}")
        return 1
    (args.out / "run.json").write_text(json.dumps(result, indent=1))
    return 0


if __name__ == "__main__":
    sys.exit(main())
