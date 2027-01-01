"""Conveyor search rig (SE-2594): loads a world on an isolated Magnetar server (Linux) with the
Performance plugin of this checkout and the conveyor probe, then prints what the probe found.

    CONVEYOR_SLOT=60 python3 rig.py <world dir> --tag NAME [--option NAME=VALUE]
        [--seconds 600] [--passes 3] [--cpus 0-7] [--bench]

--passes N   compare passes: the probe runs a sample of conveyor queries with FixConveyorSearch
             off and on in the same tick and counts the results that differ (must be 0)
--option     sets a Performance config option (repeatable), FixConveyorSearch=false for the
             baseline of a timing run; the others keep their server defaults
--seconds    how long to run after the world is ready; the probe logs tick times every 10 s
             and inventory totals every minute (item flow)
--cpus       pins the server to these cores (taskset), for timing runs
--bench      runs under run-bench.sh (alone on the machine) instead of run-test.sh

Results go to ~/.se-test/<task>-ds0/runs/<tag>. summarize.py compares runs.
Slot rules: testing/parallel-test-work/README.md in the workspace. MAGNETAR names the Magnetar
install and DS64 the Dedicated Server; nothing in them is written.
"""

import argparse
import os
import re
import shutil
import signal
import subprocess
import sys
import time
from pathlib import Path

HOME = Path.home()
HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"

SLOT = int(os.environ["CONVEYOR_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = HOME / f".se-test/{TASK}-ds0"
CONFIG = ROOT / "magnetar"
DATA = ROOT / "data"

SOURCES = """<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <ShowWarning>false</ShowWarning>
  <LocalHubSources />
  <RemoteHubSources>
    <RemoteHub><Name>Magnetar Hub</Name><Repo>CometWorks/magnetar-hub</Repo><Branch>main</Branch><Enabled>true</Enabled><Trusted>true</Trusted></RemoteHub>
  </RemoteHubSources>
  <RemotePluginSources />
  <LocalPluginSources>
    <LocalPlugin><Name>conveyor-probe</Name><Folder>{probe}</Folder><File>ConveyorProbe.xml</File><Enabled>true</Enabled></LocalPlugin>
    <LocalPlugin><Name>{perf}</Name><Folder>{repo}</Folder><File>PerformanceServer.xml</File><Enabled>true</Enabled></LocalPlugin>
  </LocalPluginSources>
  <ModSources />
</SourcesConfig>
"""

DS_CFG = """<?xml version="1.0" encoding="utf-8"?>
<MyConfigDedicated xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <LoadWorld>{world}</LoadWorld>
  <IP>127.0.0.1</IP>
  <SteamPort>{steam_port}</SteamPort>
  <ServerPort>{port}</ServerPort>
  <Administrators />
  <ServerName>SE-2594 conveyor rig</ServerName>
  <WorldName>{name}</WorldName>
  <PauseGameWhenEmpty>false</PauseGameWhenEmpty>
  <AutoRestartEnabled>false</AutoRestartEnabled>
  <AutoUpdateEnabled>false</AutoUpdateEnabled>
  <IgnoreLastSession>true</IgnoreLastSession>
  <RemoteApiEnabled>false</RemoteApiEnabled>
  <AutodetectDependencies>true</AutodetectDependencies>
  <NetworkType>steam</NetworkType>
</MyConfigDedicated>
"""


def server_pids() -> list[int]:
    """Processes of this rig's server: every process whose command line names its config folder"""
    pids = []
    for proc in Path("/proc").iterdir():
        try:
            if (
                proc.name.isdigit()
                and str(CONFIG).encode() in (proc / "cmdline").read_bytes()
            ):
                pids.append(int(proc.name))
        except OSError:
            pass
    return pids


def stop(group: int | None) -> None:
    if group is not None:
        try:
            os.killpg(group, signal.SIGTERM)
        except ProcessLookupError:
            pass
    deadline = time.monotonic() + 60
    while server_pids() and time.monotonic() < deadline:
        time.sleep(1)
    for pid in server_pids():
        os.kill(pid, signal.SIGKILL)


def configure(world: Path, options: list[str]) -> None:
    (CONFIG / "Sources").mkdir(parents=True, exist_ok=True)
    (CONFIG / "Profiles").mkdir(exist_ok=True)
    (CONFIG / "Sources/sources.xml").write_text(
        SOURCES.format(
            probe=HERE / "probe-plugin", repo=REPO, perf=PERFORMANCE_SERVER_ID
        )
    )
    if not (CONFIG / "config.xml").exists():
        (CONFIG / "config.xml").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<CoreConfig><DataHandlingConsent>false</DataHandlingConsent></CoreConfig>\n'
        )
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ("conveyor-probe", PERFORMANCE_SERVER_ID)
    )
    (CONFIG / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>"
        "<Local /><Mods /></Profile>\n"
    )

    # A fresh copy each run, so runs start from the same state
    target = DATA / "Saves" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    for sbc in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / sbc
        if path.exists():
            text = path.read_text(encoding="utf-8")
            text = re.sub(
                r"<AutoSaveInMinutes>\d+</AutoSaveInMinutes>",
                "<AutoSaveInMinutes>0</AutoSaveInMinutes>",
                text,
            )
            text = text.replace(
                "<TrashRemovalEnabled>true</TrashRemovalEnabled>",
                "<TrashRemovalEnabled>false</TrashRemovalEnabled>",
            )
            path.write_text(text, encoding="utf-8")
    (DATA / "SpaceEngineers-Dedicated.cfg").write_text(
        DS_CFG.format(
            world=target,
            name=world.name,
            port=28000 + 10 * SLOT,
            steam_port=29000 + 10 * SLOT,
        )
    )
    for old in DATA.glob("*.log"):
        old.unlink()

    # The server plugin reads <UserDataPath>/Performance.cfg; options it lacks keep their defaults
    values = "".join(
        f"  <{k}>{v}</{k}>\n" for k, v in (o.split("=", 1) for o in options)
    )
    (DATA / "Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n{values}</PerformanceConfig>\n'
    )


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--tag", required=True)
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--seconds", type=int, default=600)
    ap.add_argument("--passes", type=int, default=0)
    ap.add_argument(
        "--warmup", type=int, default=1200, help="ticks before the first pass"
    )
    ap.add_argument("--every", type=int, default=1800, help="ticks between passes")
    ap.add_argument(
        "--power",
        action="store_true",
        help="check the FixConveyor cache against a battery switched off and on",
    )
    ap.add_argument(
        "--breaks",
        action="store_true",
        help="check the FixConveyor cache against connections that end",
    )
    ap.add_argument("--cpus", default=None)
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--ram", default="8")
    args = ap.parse_args()

    out = ROOT / "runs" / args.tag
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)
    log = out / "server.log"

    stop(None)
    configure(args.world.resolve(), args.option)
    runner = "run-bench.sh" if args.bench else "run-test.sh"
    command = [str(MAGNETAR / "MagnetarInterim.bin")]
    if args.cpus:
        command = ["taskset", "-c", args.cpus, *command]
    process = subprocess.Popen(
        [
            str(PARALLEL / runner), "se1", args.ram, "--", *command,
            "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
            "-config", str(CONFIG), "-ds64", str(DS64), "-path", str(DATA),
        ],  # fmt: skip
        cwd=MAGNETAR,
        env={
            **os.environ,
            "CONVEYOR_PROBE_DIR": str(out),
            "CONVEYOR_PROBE_PASSES": str(args.passes),
            "CONVEYOR_PROBE_WARMUP": str(args.warmup),
            "CONVEYOR_PROBE_EVERY": str(args.every),
            "CONVEYOR_PROBE_POWER": str(int(args.power)),
            "CONVEYOR_PROBE_BREAKS": str(int(args.breaks)),
        },
        stdout=open(log, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    ticks = out / "ticks.log"
    compare = out / "compare.log"
    checks = [
        out / f"{name}.log" for name in ("power", "breaks") if getattr(args, name)
    ]
    wanted = args.seconds // 10
    ready = None
    try:
        deadline = started + (7200 if args.bench else 0) + 1800 + args.seconds
        while time.monotonic() < deadline:
            if not server_pids() and process.poll() is not None:
                print("server exited")
                break
            lines = ticks.read_text().splitlines() if ticks.exists() else []
            if lines and ready is None:
                ready = time.monotonic()
                print(f"world ready after {ready - started:.0f} s", flush=True)
            passes_done = not args.passes or (
                compare.exists() and "done" in compare.read_text()
            )
            checks_done = all(
                path.exists() and "done" in path.read_text() for path in checks
            )
            if len(lines) >= wanted and passes_done and checks_done:
                break
            time.sleep(5)
    finally:
        stop(process.pid)
        for extra in [*DATA.glob("*.log"), CONFIG / "info.log"]:
            if extra.exists():
                shutil.copy(extra, out / extra.name)

    if compare.exists():
        print(compare.read_text().rstrip())
    lines = ticks.read_text().splitlines() if ticks.exists() else []
    print(f"{len(lines)} tick lines in {out}")
    failed = not lines
    for path in checks:
        report = path.read_text() if path.exists() else ""
        print(report.rstrip())
        failed |= "FAIL" in report or "done" not in report
    return int(failed)


if __name__ == "__main__":
    sys.exit(main())
