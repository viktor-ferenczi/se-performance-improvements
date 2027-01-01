"""PB restart rig (DIS-291): do the scripts of new programmable blocks start, and do stopped ones
stay stopped? Starts a survival world on an isolated Magnetar server (Linux) with the Performance
plugin of a checkout and the PB restart probe, which has a ship welder build PBs from a projection,
builds others with the call the welder makes, pastes grids, brings grids back with the same ids, and
changes owners and programs while the compiles are queued.

    PB_SLOT=60 python3 rig.py --tag NAME [--plugin CHECKOUT] [--option NAME=VALUE]

--plugin   the Performance checkout to test (default: this one)
--option   sets a Performance config option (repeatable); the others keep their server defaults

Prints the table of the probe and PASS or FAIL for each case against EXPECTED, which is what the
game does on its own: --option CompileOnWorkerThreads=false has to pass as well. Results go to
~/.se-test/<task>-ds0/runs/<tag>. Exit code 0 when every case passes.
Slot rules: testing/parallel-test-work/README.md in the workspace. MAGNETAR names the Magnetar
install and DS64 the Dedicated Server; nothing in them is written. HUB_SOURCES can name the Sources
folder of another Magnetar config, whose cached plugin hub is used then instead of asking GitHub.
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
RUNNER = WORKSPACE / "testing/parallel-test-work/run-test.sh"
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
WORLD = DS64.parent / "Content/CustomWorlds/Empty World"
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"

SLOT = int(os.environ["PB_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = HOME / f".se-test/{TASK}-ds0"
CONFIG = ROOT / "magnetar"
DATA = ROOT / "data"

# Script state at the end, and the constructors that ran: P is the program the block came with, E
# the edited one. A queued compile that is dropped never constructs, so a stopped script may have
# fewer ("-") than in the game.
EXPECTED = {
    "weld": ("runs", {"P"}),
    "owners": ("runs", {"P"}),
    "edit": ("runs", {"E"}),
    "edit+owner": ("stopped", {"E", "-"}),
    "owner+recompile": ("runs", {"P"}),
    "off": ("runs", {"P"}),
    "closed": ("gone", {"-"}),
    "late owner": ("stopped", {"P", "-"}),
    "running owner": ("stopped", {"P"}),
    "exception": ("stopped", {"P"}),
    "window": ("stopped", {"P", "-"}),
    "restart": ("runs", {"PP"}),
    "yard": ("runs", {"P"}),
    "yard private": ("stopped", {"P"}),
    "paste+exception": ("stopped", {"P"}),
    "return+exception": ("stopped", {"P"}),
    "welder": ("runs", {"P"}),
    "paste": ("runs", {"P"}),
    "paste+owner": ("runs", {"P"}),
    "return": ("runs", {"P"}),
    "return+owner": ("runs", {"P"}),
}

SOURCES = """<?xml version="1.0" encoding="utf-8"?>
<SourcesConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <ShowWarning>false</ShowWarning>
  <LocalHubSources />
  <RemoteHubSources>
    <RemoteHub><Name>Magnetar Hub</Name><Repo>CometWorks/magnetar-hub</Repo><Branch>main</Branch>{cached}<Enabled>true</Enabled><Trusted>true</Trusted></RemoteHub>
  </RemoteHubSources>
  <RemotePluginSources />
  <LocalPluginSources>
    <LocalPlugin><Name>pb-restart-probe</Name><Folder>{probe}</Folder><File>PbRestartProbe.xml</File><Enabled>true</Enabled></LocalPlugin>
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
  <ServerName>PB restart rig</ServerName>
  <WorldName>PB restart</WorldName>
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


def setting(text: str, name: str, value: str) -> str:
    """The world file with this session setting, added when it isn't there"""
    line = f"<{name}>{value}</{name}>"
    text, found = re.subn(f"<{name}>[^<]*</{name}>", line, text)
    if not found:
        text = re.sub(r"(<(?:Settings|MyObjectBuilder_WorldConfiguration)\b[^>]*>)", rf"\1{line}", text, count=1)  # fmt: skip
    return text


def configure(plugin: Path, options: list[str]) -> None:
    (CONFIG / "Sources").mkdir(parents=True, exist_ok=True)
    (CONFIG / "Profiles").mkdir(exist_ok=True)
    cached = ""
    if hub := os.environ.get("HUB_SOURCES"):
        shutil.copytree(Path(hub) / "Hubs", CONFIG / "Sources/Hubs", dirs_exist_ok=True)
        text = (Path(hub) / "sources.xml").read_text()
        now = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())
        commit = re.search("<Hash>.*?</Hash>", text)[0]
        cached = f"<LastCheck>{now}</LastCheck>{commit}"
    (CONFIG / "Sources/sources.xml").write_text(
        SOURCES.format(
            probe=HERE / "probe-plugin",
            repo=plugin,
            perf=PERFORMANCE_SERVER_ID,
            cached=cached,
        )
    )
    (CONFIG / "config.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<CoreConfig><DataHandlingConsent>false</DataHandlingConsent></CoreConfig>\n'
    )
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ("pb-restart-probe", PERFORMANCE_SERVER_ID)
    )
    (CONFIG / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>"
        "<Local /><Mods /></Profile>\n"
    )

    # A fresh world and a fresh compile cache each run
    shutil.rmtree(DATA, ignore_errors=True)
    (CONFIG / "info.log").unlink(missing_ok=True)
    target = DATA / "Saves/PB restart"
    shutil.copytree(WORLD, target)
    for path in target.glob("*B5"):
        path.unlink()
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        text = path.read_text(encoding="utf-8-sig")
        for key, value in (
            ("GameMode", "Survival"),
            ("EnableIngameScripts", "true"),
            ("ExperimentalMode", "true"),
            ("EnableResearch", "false"),  # the probe owner has unlocked nothing
            ("AutoSaveInMinutes", "0"),
            ("TrashRemovalEnabled", "false"),
        ):
            text = setting(text, key, value)
        path.write_text(text, encoding="utf-8")
    (DATA / "SpaceEngineers-Dedicated.cfg").write_text(
        DS_CFG.format(
            world=target, port=28000 + 10 * SLOT, steam_port=29000 + 10 * SLOT
        )
    )
    values = "".join(
        f"  <{k}>{v}</{k}>\n" for k, v in (o.split("=", 1) for o in options)
    )
    (DATA / "Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n{values}</PerformanceConfig>\n'
    )


def failures(text: str) -> int:
    """Prints PASS or FAIL for every expected case and returns how many failed"""
    rows = {
        r[0]: r for r in (line.split("\t") for line in text.splitlines()) if len(r) > 4
    }
    failed = 0
    for name, (state, constructed) in EXPECTED.items():
        row = rows.get(name, [name, "missing", "-"])
        good = row[1] == state and row[2] in constructed
        failed += not good
        print(
            f"{'PASS' if good else 'FAIL'}  {name}: {row[1]}"
            + (
                ""
                if good
                else f", constructed {row[2]}; expected {state}, constructed {' or '.join(sorted(constructed))}"
            )
        )
    return failed


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--tag", required=True)
    ap.add_argument("--plugin", type=Path, default=REPO)
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--seconds", type=int, default=600)
    ap.add_argument("--ram", default="4")
    args = ap.parse_args()

    out = ROOT / "runs" / args.tag
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)

    stop(None)
    configure(args.plugin.resolve(), args.option)
    process = subprocess.Popen(
        [
            str(RUNNER), "se1", args.ram, "--", str(MAGNETAR / "MagnetarInterim.bin"),
            "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
            "-config", str(CONFIG), "-ds64", str(DS64), "-path", str(DATA),
        ],  # fmt: skip
        cwd=MAGNETAR,
        env={**os.environ, "PB_PROBE_DIR": str(out)},
        stdout=open(out / "server.log", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    result = out / "result.tsv"
    try:
        deadline = time.monotonic() + 1800 + args.seconds  # 1800: the RAM guard's wait
        while time.monotonic() < deadline and not result.exists():
            if process.poll() is not None and not server_pids():
                print("server exited")
                break
            info = CONFIG / "info.log"
            if info.exists() and "Failed to build" in info.read_text(errors="replace"):
                print("a plugin does not build, see info.log")
                break
            time.sleep(2)
        time.sleep(1)
    finally:
        stop(process.pid)
        for extra in [*DATA.glob("*.log"), CONFIG / "info.log"]:
            if extra.exists():
                shutil.copy(extra, out / extra.name)

    text = result.read_text() if result.exists() else "no result\n"
    print(text)
    if not text.endswith("done\n"):
        return 1
    failed = failures(text)
    print(f"{len(EXPECTED) - failed} of {len(EXPECTED)} cases pass")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())
