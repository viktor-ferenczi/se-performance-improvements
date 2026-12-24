"""SE-3031: the client scenes of bench.py on Pulsar Legacy (.NET Framework), on Windows.

    set BENCH_DIR=C:\\ws\\tmp\\SE-3031
    uv run --no-project --with httpx python Tools/SchedulerBench/legacy.py planet lifters

Legacy has the Performance branch with the prototype, Remote, JitProbe.xml and SchedProbe.xml
registered as dev folders and enabled. BENCH_DIR/worlds has the worlds of `bench.py prepare`.
Starts Legacy.exe once per run, with its game data in BENCH_DIR/data, loads the world, spawns the
player and waits for the measured time. The worker counts come from the game log. A run that
already has a result is skipped, so an interrupted series goes on where it was; summary at the end.
"""

import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path
from types import SimpleNamespace

import bench

ROOT = bench.bench_dir()
DATA = ROOT / "data"
PROBE = ROOT / "probe"
PULSAR = Path(os.environ["APPDATA"]) / "Pulsar"
PORT = 24168
# The game's own counts twice, what .NET 10 has, and wide
ARMS = {"game-a": None, "interim": [8, 8, 16], "wide": [14, 14, 16], "game-b": None}


def load_rig():
    """rig.py wants a claimed slot when it is imported; its setup and spawn code are reused"""
    slot = ROOT / "home/.se-test/slots/0"
    slot.mkdir(parents=True, exist_ok=True)
    (slot / "owner").write_text("se3031")
    profile, os.environ["USERPROFILE"] = os.environ["USERPROFILE"], str(ROOT / "home")
    os.environ["JIT_SLOT"] = "0"
    sys.path[:0] = [
        str(bench.HERE.parent / "JitProfile"),
        str(bench.WORKSPACE / "se1/plugins/remote/skills/se-remote"),
    ]
    import rig

    os.environ["USERPROFILE"] = profile
    return rig


def configure(rig, world: str) -> Path:
    DATA.mkdir(parents=True, exist_ok=True)
    (DATA / "ColdStart.txt").touch()
    (DATA / "Remote.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig><Enabled>true</Enabled>'
        f"<ListenIP>127.0.0.1</ListenIP><ListenPort>{PORT}</ListenPort>"
        "<AdminPassword>SpaceEngineers</AdminPassword></PluginConfig>\n"
    )
    config = DATA / "SpaceEngineers.cfg"
    if not config.exists():
        shutil.copy(
            Path(os.environ["APPDATA"]) / "SpaceEngineers/SpaceEngineers.cfg", config
        )
    rig.set_game_cfg(config, {**rig.CLIENT_CFG, "VerticalSync": "0"})
    target = DATA / "Saves/tests" / world
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(ROOT / "worlds" / world, target)
    shutil.rmtree(PROBE, ignore_errors=True)
    PROBE.mkdir()
    for log in DATA.glob("SpaceEngineers*.log"):
        log.unlink()
    return target


def run(rig, scene: str, arm: str, out: Path) -> dict:
    from se_remote import RemoteAPI

    spec = bench.SCENES[scene]
    target = configure(rig, spec["world"])
    env = {
        **os.environ,
        "JIT_PROBE_DIR": str(PROBE),
        "JIT_PROBE_SECONDS": str(spec["seconds"]),
    }
    env.pop(bench.OPTION, None)
    if ARMS[arm]:
        env[bench.OPTION] = ",".join(map(str, ARMS[arm]))
    if scene in bench.TOURS:
        env["SCHED_PROBE_STOPS"] = ";".join(
            " ".join(map(str, s)) for s in bench.TOURS[scene]
        )
        env["SCHED_PROBE_FIRST_STOP"] = str(bench.WARMUP)
        env["SCHED_PROBE_STOP_SECONDS"] = str(bench.STOP_SECONDS)
    game = subprocess.Popen(
        [
            str(PULSAR / "Legacy.exe"), "-noprompt", "-noupdate", "-nosplash", "-stablelogs",
            "-sources", "-lazySteam", "--no-steam", "-appdata", str(DATA),
        ],
        cwd=PULSAR,
        env=env,
    )  # fmt: skip
    api = RemoteAPI(
        f"http://127.0.0.1:{PORT}", username="admin", password="SpaceEngineers"
    )
    probe_log = lambda: (
        (PROBE / "probe.log").read_text(errors="replace")
        if (PROBE / "probe.log").exists()
        else ""
    )
    try:
        api.wait_for_api(600)
        try:
            api.load(str(target))
        except Exception:  # noqa: BLE001 -- the load outlives the HTTP timeout
            pass
        deadline = time.monotonic() + 900
        while "world ready" not in probe_log():
            if time.monotonic() > deadline:
                raise ValueError("the world never got ready")
            time.sleep(2)
        rig.Client.spawn(SimpleNamespace(api=api))
        while "done after" not in probe_log():
            if time.monotonic() > deadline + spec["seconds"]:
                raise ValueError("the measured time never ended")
            time.sleep(2)
    finally:
        try:
            api.exit_game(force=True)
        except Exception:  # noqa: BLE001 -- the game may be gone already
            pass
        # Pulsar may start the game as another process and end, so wait for the API to go away
        for _ in range(60):
            time.sleep(2)
            try:
                api.ping()
            except Exception:  # noqa: BLE001
                break
        if game.poll() is None:
            try:
                game.wait(60)
            except subprocess.TimeoutExpired:
                game.kill()
    text = (DATA / "SpaceEngineers.log").read_text(encoding="utf-8", errors="replace")
    shutil.copytree(PROBE, out / "probe", dirs_exist_ok=True)
    shutil.copy(DATA / "SpaceEngineers.log", out)
    found = re.findall(r"Parallel workers: \[([\d, ]+)\]", text)
    if not found:
        raise ValueError("no 'Parallel workers' line in the game log")
    workers = [int(n) for n in found[-1].split(",")]
    if ARMS[arm] and workers != ARMS[arm]:
        raise ValueError(f"workers {workers} instead of {ARMS[arm]}")
    if not ARMS[arm] and workers in ARMS.values():
        raise ValueError(f"workers {workers}: the option was set in a game run")
    metrics = bench.probe_metrics(
        out / "probe", bench.WARMUP, spec["seconds"], scene in bench.TOURS
    )
    return {"scene": scene, "arm": arm, "workers": workers, "metrics": metrics}


def main() -> int:
    scenes = sys.argv[1:]
    if not scenes or any(
        bench.SCENES.get(s, {}).get("mode") != "client" for s in scenes
    ):
        sys.exit("usage: legacy.py planet|lifters ...")
    rig = load_rig()
    failures = 0
    for scene in scenes:
        runs = [("warm", "game-a")]
        runs += [(b, a) for b in range(5) for a in bench.order(list(ARMS), b)]
        for block, arm in runs:
            result = bench.run_file(scene, arm, block)
            if result.exists():
                continue
            result.parent.mkdir(parents=True, exist_ok=True)
            try:
                result.write_text(
                    json.dumps(run(rig, scene, arm, result.parent), indent=1)
                )
                failures = 0
                print("PASS", scene, block, arm, flush=True)
            except (
                Exception
            ) as e:  # noqa: BLE001 -- reported, the next run starts afresh
                failures += 1
                print("FAIL", scene, block, arm, e, flush=True)
                if failures == 2:
                    return 1
    return bench.summary(scenes)


if __name__ == "__main__":
    sys.exit(main())
