"""SE-2603 thruster damage rig on an offline game: loads a world in an isolated headless Pulsar client
(Linux) with this checkout's Performance plugin, the flame probe and Remote, and prints the probe's
summary. Same options and output as rig.py, which runs the dedicated server.

    FLAME_SLOT=34 FLAME_PULSAR_TEMPLATE=<Pulsar folder> python3 client.py <world dir> --fix on|off
        [--scenario] [--disable] [--no-verify] [--warmup FRAMES] [--frames FRAMES] [--cpus LIST] [--out DIR]

The client folder <task>-c0 is made once from FLAME_PULSAR_TEMPLATE (a Pulsar folder whose
Legacy/Sources lists Remote, LinuxCompat and DotNetCompat as dev folders, default ~/.config/Pulsar)
with testing/pulsar-dev-instances/new-pulsar-instance.sh. REMOTE names the Remote plugin checkout.
"""

import argparse
import base64
import json
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.request
import xml.etree.ElementTree as ET
from pathlib import Path

import rig

HOME = Path.home()
CLIENT_ROOT = HOME / f".se-test/{rig.TASK}-c0"
CLIENT_DATA = HOME / f".se-test/{rig.TASK}-c0-data"
PROBE_DIR = CLIENT_DATA / "probe"
BIN64 = Path(
    os.environ.get("BIN64", HOME / ".steam/steam/steamapps/common/SpaceEngineers/Bin64")
)
REMOTE = Path(os.environ.get("REMOTE", rig.WORKSPACE / "se1/plugins/remote"))
TEMPLATE = Path(os.environ.get("FLAME_PULSAR_TEMPLATE", HOME / ".config/Pulsar"))
PERFORMANCE_CLIENT_ID = "viktor-ferenczi/se-performance-improvements"
PORT = 25000 + 10 * rig.SLOT
CLIENT_ID = 76561199500010000 + 10 * rig.SLOT
AUTH = "Basic " + base64.b64encode(b"admin:SpaceEngineers").decode()


def api(path: str, body: dict | None = None):
    request = urllib.request.Request(
        f"http://127.0.0.1:{PORT}{path}",
        data=None if body is None else json.dumps(body).encode(),
        headers={"Authorization": AUTH, "Content-Type": "application/json"},
        method="GET" if body is None else "POST",
    )
    with urllib.request.urlopen(request, timeout=30) as response:
        text = response.read().decode()
        return json.loads(text) if text else None


def setup(world: Path, options: dict[str, str]) -> Path:
    if not (CLIENT_ROOT / "Interim.bin").exists():
        subprocess.run(
            [
                str(
                    rig.WORKSPACE
                    / "testing/pulsar-dev-instances/new-pulsar-instance.sh"
                ),
                str(CLIENT_ROOT),
                str(TEMPLATE),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )
    legacy = CLIENT_ROOT / "Legacy"
    shutil.rmtree(legacy / "DevFolder", ignore_errors=True)
    tree = ET.parse(legacy / "Sources/sources.xml")
    local = tree.getroot().find("LocalPluginSources")
    keep = {"remote", "linux-compat", "dotnet-compat", "error-reporting"}
    for plugin in list(local):
        if plugin.findtext("Name") not in keep:
            local.remove(plugin)
    for name, folder, file in (
        ("flame-probe", rig.HERE / "probe-plugin", "FlameProbe.xml"),
        (PERFORMANCE_CLIENT_ID, rig.REPO, "PerformanceClient.xml"),
    ):
        plugin = ET.SubElement(local, "LocalPlugin")
        for tag, value in (
            ("Name", name),
            ("Folder", str(folder)),
            ("File", file),
            ("Enabled", "true"),
        ):
            ET.SubElement(plugin, tag).text = value
    tree.write(legacy / "Sources/sources.xml", encoding="utf-8", xml_declaration=True)
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ("remote", "flame-probe", PERFORMANCE_CLIENT_ID)
    )
    (legacy / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder><Local /><Mods /></Profile>\n",
        encoding="utf-8",
    )

    CLIENT_DATA.mkdir(parents=True, exist_ok=True)
    (CLIENT_DATA / "Remote.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        "<PluginConfig><Enabled>true</Enabled><ListenIP>127.0.0.1</ListenIP>"
        f"<ListenPort>{PORT}</ListenPort><AdminPassword>SpaceEngineers</AdminPassword></PluginConfig>\n",
        encoding="utf-8",
    )
    if not (CLIENT_DATA / "SpaceEngineers.cfg").exists():
        shutil.copy(
            HOME / ".config/SpaceEngineers/SpaceEngineers.cfg",
            CLIENT_DATA / "SpaceEngineers.cfg",
        )

    # The client plugin keeps its options in <appdata>/Storage/Performance.cfg
    storage = CLIENT_DATA / "Storage"
    storage.mkdir(exist_ok=True)
    lines = "".join(f"  <{k}>{v}</{k}>\n" for k, v in options.items())
    (storage / "Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<Config>\n{lines}</Config>\n',
        encoding="utf-8",
    )

    target = CLIENT_DATA / "Saves" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    for sbc in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / sbc
        if path.exists():
            text = path.read_text(encoding="utf-8-sig")
            text = re.sub(
                r"<OnlineMode>\w+</OnlineMode>",
                "<OnlineMode>OFFLINE</OnlineMode>",
                text,
            )
            text = re.sub(
                r"<AutoSaveInMinutes>\d+</AutoSaveInMinutes>",
                "<AutoSaveInMinutes>0</AutoSaveInMinutes>",
                text,
            )
            text = text.replace(
                "<TrashRemovalEnabled>true</TrashRemovalEnabled>",
                "<TrashRemovalEnabled>false</TrashRemovalEnabled>",
            )
            # Room for the scenario's floating objects (Safe Zone Space Test allows 56)
            text = re.sub(
                r"<MaxFloatingObjects>\d+</MaxFloatingObjects>",
                "<MaxFloatingObjects>1000</MaxFloatingObjects>",
                text,
            )
            path.write_text(text, encoding="utf-8")
    return target


def client_pids() -> list[int]:
    marker = str(CLIENT_DATA).encode()
    pids = []
    for proc in Path("/proc").iterdir():
        try:
            if proc.name.isdigit() and marker in (proc / "cmdline").read_bytes():
                pids.append(int(proc.name))
        except OSError:
            pass
    return pids


def stop() -> None:
    for pid in client_pids():
        try:
            os.kill(pid, 9)
        except ProcessLookupError:
            pass


def probe_log() -> str:
    log = PROBE_DIR / "probe.log"
    return log.read_text(errors="replace") if log.exists() else ""


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--fix", choices=("on", "off"), required=True)
    ap.add_argument("--scenario", action="store_true")
    ap.add_argument("--disable", action="store_true")
    ap.add_argument("--no-verify", action="store_true")
    ap.add_argument("--warmup", type=int, default=1800)
    ap.add_argument("--frames", type=int, default=3600)
    ap.add_argument("--cpus", default="")
    ap.add_argument("--out", type=Path)
    ap.add_argument("--ram", default="8")
    args = ap.parse_args()

    world = args.world.resolve()
    out = (
        args.out
        or HOME
        / f".se-test/{rig.TASK}-results/{world.name.replace(' ', '')}-client-{args.fix}"
    )
    stop()
    save = setup(world, {"FixThrusterDamage": "true" if args.fix == "on" else "false"})
    shutil.rmtree(PROBE_DIR, ignore_errors=True)
    PROBE_DIR.mkdir(parents=True)

    command = [
        str(CLIENT_ROOT / "Interim.bin"), "-bin64", str(BIN64), "-multiInstance", "-lazySteam", "-noprompt",
        "-noupdate", "-nosplash", "-stablelogs", "-sources", "--no-steam", "--client-id", str(CLIENT_ID),
        "-appdata", str(CLIENT_DATA), "--quality", "minimal", "--resolution", "640x480", "--no-audio",
        "--headless", "--no-render",
    ]  # fmt: skip
    if args.cpus:
        command = ["taskset", "-c", args.cpus] + command
    env = {
        **os.environ,
        "PULSAR_NO_RENDER": "true",
        "FLAME_PROBE_DIR": str(PROBE_DIR),
        "FLAME_PROBE_WARMUP": str(args.warmup),
        "FLAME_PROBE_FRAMES": str(args.frames),
        "FLAME_PROBE_VERIFY": "0" if args.no_verify else "1",
        "FLAME_PROBE_SCENARIO": "1" if args.scenario else "0",
        "FLAME_PROBE_DISABLE": "1" if args.disable else "0",
    }
    subprocess.Popen(
        [str(rig.PARALLEL / "run-test.sh"), "se1", args.ram, "--"] + command,
        cwd=CLIENT_ROOT,
        env=env,
        stdout=open(CLIENT_DATA / "launch.log", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    result = "TIMEOUT"
    try:
        loaded = False
        while time.monotonic() - started < rig.TIMEOUT:
            time.sleep(5)
            log = probe_log()
            if "DONE" in log:
                result = "finished"
                break
            if time.monotonic() - started > 60 and not client_pids():
                result = "CLIENT STOPPED"
                break
            try:
                if not loaded:
                    api("/v1/game/state")
                    api("/v1/game/load", {"path": str(save)})
                    loaded = True
                elif "world ready" not in log:
                    focused = api("/v1/ui/screens/focused") or {}
                    if "MessageBox" in json.dumps(focused):
                        api("/v1/input/key", {"key": "Enter"})
            except Exception:  # noqa: BLE001 -- the API is not up yet, or busy loading
                pass
    finally:
        stop()
        shutil.rmtree(out, ignore_errors=True)
        shutil.copytree(PROBE_DIR, out)
        if (CLIENT_DATA / "SpaceEngineers.log").exists():
            shutil.copy(CLIENT_DATA / "SpaceEngineers.log", out / "SpaceEngineers.log")
    print(f"== {result} after {time.monotonic() - started:.0f} s; output in {out}")
    log = (
        (out / "probe.log").read_text(errors="replace")
        if (out / "probe.log").exists()
        else ""
    )
    print(
        "\n".join(
            line
            for line in log.splitlines()
            if any(k in line for k in ("SUMMARY", "VIOLATION", "loaded", "paste at"))
        )
    )
    return 0 if result == "finished" and "VIOLATION" not in log else 1


if __name__ == "__main__":
    sys.exit(main())
