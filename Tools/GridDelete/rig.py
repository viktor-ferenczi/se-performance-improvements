"""Grid delete rig (SE-3385): loads a world on an isolated Magnetar server (Linux) with the
Performance plugin of this checkout and the grid delete probe, which builds stations of several
sizes and deletes each in one call. Prints the time by block count and what is left behind.

    DELETE_SLOT=60 python3 rig.py <world dir> --tag NAME [--option NAME=VALUE]
        [--sizes 1600,9600,30400] [--ballast 30400] [--returns] [--projections 12] [--cpus 0-7] [--bench]

--option     sets a Performance config option (repeatable); the others keep their server defaults
--sizes      block counts of the stations, in order
--ballast    blocks of a station that stays in the world meanwhile (default 0)
--returns    each station comes back with the same ids in the tick it was deleted in; return.txt says
             whether it is complete and has the event handlers it had, lists.txt which events have
             an entry per block. Then two stations are merged, and a client leaves that had the
             terminal and the text of a panel open
--projections  instead of the stations: that many projections of the first size are closed in one
             frame; projections.txt has the longest deletion and what is left
--broadcast  instead of the stations: pairs of antenna and broadcast controller counts; broadcast.txt has
             the time to build and to delete a station of the first size with them, and what a
             controller says about its antennas as they come and go. Fails when it says something
             else than in the vanilla game, or when 10 blocks added and removed take over 50 ms:
             with 50,50 or more that is the case without FixBroadcastController
--cpus       pins the server to these cores (taskset), for timing runs
--bench      runs under run-bench.sh (alone on the machine) instead of run-test.sh

Results go to ~/.se-test/<task>-ds0/runs/<tag>/delete.tsv: total time and the time of its parts in
ms (a part contains the parts it calls), collections and MB allocated during the deletion, blocks
still in memory after a full collection, and the game's counts before the station and after it.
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

SLOT = int(os.environ["DELETE_SLOT"])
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
    <LocalPlugin><Name>grid-delete-probe</Name><Folder>{probe}</Folder><File>GridDeleteProbe.xml</File><Enabled>true</Enabled></LocalPlugin>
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
  <ServerName>SE-3385 grid delete rig</ServerName>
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
        for i in ("grid-delete-probe", PERFORMANCE_SERVER_ID)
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


# A new antenna has no power in its first tick
BROADCAST_SAYS = (
    "built: works; switched off: off; one left, off: off; removed: none; one added: off"
)


def broadcast_problems(text: str) -> list[str]:
    """SE-3389: what is wrong in broadcast.txt"""
    problems = [
        f"slow edit: {ms} ms"
        for ms in re.findall(r"added and removed in ([\d.]+) ms", text)
        if float(ms) > 50
    ]
    says = re.findall(r"^  (built: .*)$", text, re.M)
    problems += [f"wrong info line: {line}" for line in says if line != BROADCAST_SAYS]
    return problems if says else ["no result"]


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--tag", required=True)
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--sizes", default="1600,4800,9600,19200,30400")
    ap.add_argument("--ballast", type=int, default=0)
    ap.add_argument("--returns", action="store_true")
    ap.add_argument("--projections", type=int, default=0)
    ap.add_argument("--broadcast", default="")
    ap.add_argument("--seconds", type=int, default=1200)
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
            "DELETE_PROBE_DIR": str(out),
            "DELETE_PROBE_SIZES": args.sizes,
            "DELETE_PROBE_RETURN": "1" if args.returns else "0",
            "DELETE_PROBE_PROJECTIONS": str(args.projections),
            "DELETE_PROBE_BALLAST": str(args.ballast),
            "DELETE_PROBE_BROADCAST": args.broadcast,
        },
        stdout=open(log, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    result = out / "delete.tsv"
    text = ""
    try:
        deadline = started + (7200 if args.bench else 0) + 600 + args.seconds
        while time.monotonic() < deadline:
            if not server_pids() and process.poll() is not None:
                print("server exited")
                break
            text = result.read_text() if result.exists() else ""
            if text.endswith("done\n") or "failed" in text:
                break
            time.sleep(2)
    finally:
        stop(process.pid)
        for extra in [*DATA.glob("*.log"), CONFIG / "info.log"]:
            if extra.exists():
                shutil.copy(extra, out / extra.name)

    for name in ("return.txt", "projections.txt", "broadcast.txt"):
        if (out / name).exists():
            text = (out / name).read_text() + text
    print(text)
    if args.broadcast:
        problems = broadcast_problems(text)
        print("\n".join(["FAIL", *problems]) if problems else "PASS")
        if problems:
            return 1
    return 0 if text.endswith("done\n") and "failed" not in text else 1


if __name__ == "__main__":
    sys.exit(main())
