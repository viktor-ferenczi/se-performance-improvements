"""Patch check rig (SE-2649): starts this checkout's Performance plugin on an isolated, headless
client or Magnetar server (Linux, Interim), once alone and once together with other plugins,
and checks that every patch is applied both times.

    PATCH_SLOT=60 python3 rig.py client --with ~/ws/se/se1/plugins/bugfixes:BugfixesClient.xml:bugfixes
    PATCH_SLOT=60 python3 rig.py server --with ~/ws/se/se1/plugins/bugfixes:BugfixesServer.xml:bugfixes

--with FOLDER:MANIFEST:ID   another plugin loaded from a dev folder in the second run (repeatable)
--world DIR                 the server's world (default: the DS's "Empty World")
--timeout SECONDS           per run (default 900)
--performance DIR           the Performance checkout to test (default: this one)

Performance logs "Applied N patches (...)" after each of its patch phases (Early, uncategorized,
Late) and "Detected conflicting code changes" when a patched game method's code is not the one
it was written for, after which it applies nothing more. A run passes when the Late phase was
applied and no conflict was logged; the check passes when both runs pass with the same number
of patches. Exit code 1 otherwise.

The client is a Pulsar instance made from PULSAR_TEMPLATE (default ~/.config/Pulsar) with a
profile of its own: only Performance and the --with plugins, plus what Pulsar always loads.
BIN64 names the game's Bin64 folder on hosts without a Steam client. MAGNETAR names the
Magnetar install and DS64 the Dedicated Server; nothing in them is written. Slot rules:
testing/parallel-test-work/README.md in the workspace.
"""

import argparse
import os
import re
import shutil
import signal
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from pathlib import Path

HOME = Path.home()
REPO = Path(__file__).resolve().parents[2]
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
TEMPLATE = Path(os.environ.get("PULSAR_TEMPLATE", HOME / ".config/Pulsar"))
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
DS = Path(
    os.environ.get(
        "DS", HOME / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer"
    )
)
DS64 = Path(os.environ.get("DS64", DS / "DedicatedServer64"))

SLOT = int(os.environ["PATCH_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
ROOT = HOME / f".se-test/{TASK}-patch-check"

PERFORMANCE = {
    "client": ("PerformanceClient.xml", "viktor-ferenczi/se-performance-improvements"),
    "server": ("PerformanceServer.xml", "454B0F55-C727-4DAB-B1A9-5AE6050A0932"),
}

# Performance's own lines; other plugins built from the same template log the same text
APPLIED = re.compile(r"Performance: Applied (\d+) patch(?:es)? \(([^)]*)\)")
CONFLICT = "Performance: Detected conflicting code changes"

DS_CFG = """<?xml version="1.0" encoding="utf-8"?>
<MyConfigDedicated xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xmlns:xsd="http://www.w3.org/2001/XMLSchema">
  <LoadWorld>{world}</LoadWorld>
  <IP>127.0.0.1</IP>
  <SteamPort>{steam_port}</SteamPort>
  <ServerPort>{port}</ServerPort>
  <Administrators />
  <ServerName>Patch check rig</ServerName>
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


def register(sources: Path, plugins: list[tuple[Path, str, str]]) -> None:
    """Points the dev folder sources of these manifests at the given folders"""
    tree = ET.parse(sources)
    local = tree.getroot().find("LocalPluginSources")
    if local is None:
        local = ET.SubElement(tree.getroot(), "LocalPluginSources")
    files = {file for _, file, _ in plugins}
    for plugin in local.findall("LocalPlugin"):
        if plugin.findtext("File") in files:
            local.remove(plugin)
    for folder, file, plugin_id in plugins:
        plugin = ET.SubElement(local, "LocalPlugin")
        for tag, value in (
            ("Name", plugin_id),
            ("Folder", str(folder)),
            ("File", file),
            ("Enabled", "true"),
        ):
            ET.SubElement(plugin, tag).text = value
    tree.write(sources, encoding="utf-8", xml_declaration=True)


def write_profile(profile: Path, ids: list[str]) -> None:
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    profile.parent.mkdir(parents=True, exist_ok=True)
    profile.write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>"
        "<Local /><Mods /></Profile>\n"
    )


def processes(marker: Path) -> list[int]:
    """Every process whose command line names this folder"""
    pids = []
    for proc in Path("/proc").iterdir():
        try:
            if (
                proc.name.isdigit()
                and str(marker).encode() in (proc / "cmdline").read_bytes()
            ):
                pids.append(int(proc.name))
        except OSError:
            pass
    return pids


def stop(group: int, marker: Path) -> None:
    try:
        os.killpg(group, signal.SIGTERM)
    except ProcessLookupError:
        pass
    deadline = time.monotonic() + 30
    while processes(marker) and time.monotonic() < deadline:
        time.sleep(1)
    for pid in processes(marker):
        os.kill(pid, signal.SIGKILL)


def prepare_client(run: Path, plugins: list[tuple[Path, str, str]]) -> list[str]:
    pulsar = ROOT / "pulsar"
    if not (pulsar / "Interim.bin").exists():
        subprocess.run(
            [
                str(WORKSPACE / "testing/pulsar-dev-instances/new-pulsar-instance.sh"),
                str(pulsar),
                str(TEMPLATE),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )
    edition = pulsar / "Interim"
    if not edition.exists():
        edition = pulsar / "Legacy"
    register(edition / "Sources/sources.xml", plugins)
    write_profile(edition / "Profiles/Current.xml", [i for _, _, i in plugins])

    appdata = run / "appdata"
    (appdata / "Storage").mkdir(parents=True)
    command = [
        str(pulsar / "Interim.bin"),
        "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
        "--no-steam", "-appdata", str(appdata), "--quality", "minimal", "--resolution", "640x480",
        "--no-audio", "--headless", "--no-render", "--client-id", str(76561199500010000 + 10 * SLOT),
    ]  # fmt: skip
    if "BIN64" in os.environ:
        command += ["-bin64", os.environ["BIN64"]]
    return command


def prepare_server(
    run: Path, plugins: list[tuple[Path, str, str]], world: Path
) -> list[str]:
    config = run / "magnetar"
    data = run / "data"
    (config / "Sources").mkdir(parents=True)
    (config / "Sources/sources.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<SourcesConfig><ShowWarning>false</ShowWarning>'
        "<LocalHubSources /><RemoteHubSources><RemoteHub><Name>Magnetar Hub</Name>"
        "<Repo>CometWorks/magnetar-hub</Repo><Branch>main</Branch><Enabled>true</Enabled>"
        "<Trusted>true</Trusted></RemoteHub></RemoteHubSources>"
        "<RemotePluginSources /><LocalPluginSources />"
        "<ModSources /></SourcesConfig>\n"
    )
    register(config / "Sources/sources.xml", plugins)
    write_profile(config / "Profiles/Current.xml", [i for _, _, i in plugins])
    (config / "config.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<CoreConfig><DataHandlingConsent>false</DataHandlingConsent></CoreConfig>\n'
    )

    target = data / "Saves" / world.name
    shutil.copytree(world, target)
    (data / "SpaceEngineers-Dedicated.cfg").write_text(
        DS_CFG.format(
            world=target,
            name=world.name,
            port=28000 + 10 * SLOT,
            steam_port=29000 + 10 * SLOT,
        )
    )
    return [
        str(MAGNETAR / "MagnetarInterim.bin"),
        "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
        "-config", str(config), "-ds64", str(DS64), "-path", str(data),
    ]  # fmt: skip


def scan(run: Path) -> tuple[list[tuple[int, str]], bool]:
    applied, conflict = [], False
    for log in run.rglob("*.log"):
        text = log.read_text(errors="replace")
        applied += [(int(n), what) for n, what in APPLIED.findall(text)]
        conflict = conflict or CONFLICT in text
    return applied, conflict


def run_once(side: str, tag: str, plugins, world: Path, timeout: int) -> dict:
    run = ROOT / "runs" / tag
    shutil.rmtree(run, ignore_errors=True)
    run.mkdir(parents=True)
    if side == "client":
        command, cwd = prepare_client(run, plugins), ROOT / "pulsar"
    else:
        command, cwd = prepare_server(run, plugins, world), MAGNETAR

    process = subprocess.Popen(
        [str(PARALLEL / "run-test.sh"), "se1", "6", "--", *command],
        cwd=cwd,
        env={**os.environ, "PULSAR_NO_RENDER": "true"},
        stdout=open(run / "launch.log", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    deadline = time.monotonic() + timeout
    try:
        while time.monotonic() < deadline and process.poll() is None:
            applied, conflict = scan(run)
            if conflict or any(what == "category 'Late'" for _, what in applied):
                time.sleep(5)  # the rest of the conflict list
                break
            time.sleep(5)
    finally:
        stop(process.pid, run)

    applied, conflict = scan(run)
    late = any(what == "category 'Late'" for _, what in applied)
    result = {
        "tag": tag,
        "patches": sum(n for n, _ in applied),
        "phases": ", ".join(f"{what}: {n}" for n, what in applied) or "none",
        "conflict": conflict,
        "ok": late and not conflict,
    }
    print(
        f"{tag:<28} {'PASS' if result['ok'] else 'FAIL'}  patches {result['patches']}"
        f"  conflict {'yes' if conflict else 'no'}  ({result['phases']})  {run}",
        flush=True,
    )
    return result


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("side", choices=("client", "server"))
    ap.add_argument("--with", dest="extra", action="append", default=[])
    ap.add_argument(
        "--world", type=Path, default=DS / "Content/CustomWorlds/Empty World"
    )
    ap.add_argument("--timeout", type=int, default=900)
    ap.add_argument("--performance", type=Path, default=REPO)
    args = ap.parse_args()

    performance = (args.performance.expanduser().resolve(), *PERFORMANCE[args.side])
    extra = []
    for spec in args.extra:
        folder, file, plugin_id = spec.rsplit(":", 2)
        extra.append((Path(folder).expanduser().resolve(), file, plugin_id))
    names = "+".join(i for _, _, i in extra)

    alone = run_once(
        args.side, f"{args.side}-alone", [performance], args.world, args.timeout
    )
    both = run_once(
        args.side, f"{args.side}-with-{names.replace('/', '_')}", [performance, *extra], args.world, args.timeout
    )  # fmt: skip
    ok = alone["ok"] and both["ok"] and alone["patches"] == both["patches"]
    print("PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
