"""DS skips rig, client side (SE-2600): loads a world offline on a headless, isolated Pulsar
client (--no-render) with the client plugin of this checkout and the dsskips probe. In an offline
game the client is the server, so this checks FixSafeZoneLoop in the client plugin the way rig.py
checks the server plugin. Same probe outputs and options as rig.py.

    DSSKIPS_SLOT=32 python3 client_test.py <world dir> --tag NAME [--check 30 --checks 100]
        [--stir 120] [--seconds 120] [--option NAME=VALUE] [--cpus 0-7]

Needs the Remote plugin checkout (REMOTE_REPO, default se1/plugins/remote) for loading the world,
and httpx for its client. PULSAR_TEMPLATE names the Pulsar folder the instance is made from
(default ~/.config/Pulsar); BIN64 names the game's Bin64 folder on hosts without a Steam client.
Slot rules: testing/parallel-test-work/README.md in the workspace.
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

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import rig  # noqa: E402

HOME = rig.HOME
REMOTE = Path(os.environ.get("REMOTE_REPO", rig.WORKSPACE / "se1/plugins/remote"))
TEMPLATE = Path(os.environ.get("PULSAR_TEMPLATE", HOME / ".config/Pulsar"))
PULSAR = HOME / f".se-test/{rig.TASK}-c0"
APPDATA = HOME / f".se-test/{rig.TASK}-c0-data"
PERFORMANCE_CLIENT_ID = "viktor-ferenczi/se-performance-improvements"


def register_source(sources: Path, name: str, folder: Path, file: str) -> None:
    tree = ET.parse(sources)
    local = tree.getroot().find("LocalPluginSources")
    if local is None:
        local = ET.SubElement(tree.getroot(), "LocalPluginSources")
    # Another entry with the same manifest would load that folder's copy instead
    for plugin in local.findall("LocalPlugin"):
        if plugin.findtext("Name") == name or plugin.findtext("File") == file:
            local.remove(plugin)
    plugin = ET.SubElement(local, "LocalPlugin")
    for tag, value in (
        ("Name", name),
        ("Folder", str(folder)),
        ("File", file),
        ("Enabled", "true"),
    ):
        ET.SubElement(plugin, tag).text = value
    tree.write(sources, encoding="utf-8", xml_declaration=True)


def prepare(world: Path, options: list[str]) -> tuple[Path, int]:
    if not (PULSAR / "Interim.bin").exists():
        subprocess.run(
            [
                str(
                    rig.WORKSPACE
                    / "testing/pulsar-dev-instances/new-pulsar-instance.sh"
                ),
                str(PULSAR),
                str(TEMPLATE),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )
    # Newer Pulsar versions keep the Interim edition's folders in Interim instead of Legacy,
    # which new-pulsar-instance.sh does not copy yet
    edition = PULSAR / "Interim"
    if (TEMPLATE / "Interim").is_dir() and not edition.exists():
        shutil.copytree(
            TEMPLATE / "Interim",
            edition,
            ignore=shutil.ignore_patterns("Preloader", "info.log"),
        )
    if not edition.exists():
        edition = PULSAR / "Legacy"
    sources = edition / "Sources/sources.xml"
    register_source(sources, "remote", REMOTE, "Remote.xml")
    register_source(sources, "performance", rig.REPO, "PerformanceClient.xml")
    register_source(
        sources, "dsskips-probe", HERE / "probe-plugin", "SafeZoneProbe.xml"
    )

    # Keep what the template's profile enables (core plugins in dev folders), add ours
    profile = edition / "Profiles/Current.xml"
    tree = ET.parse(profile)
    dev = tree.getroot().find("DevFolder")
    ids = ["remote", PERFORMANCE_CLIENT_ID, "dsskips-probe"]
    for config in list(dev):
        if config.findtext("Id") in ids:
            dev.remove(config)
    for i in ids:
        config = ET.SubElement(dev, "LocalFolderConfig")
        ET.SubElement(config, "Id").text = i
        ET.SubElement(config, "DebugBuild").text = "false"
    tree.write(profile, encoding="utf-8", xml_declaration=True)

    port = 25000 + 10 * rig.SLOT
    (APPDATA / "Storage").mkdir(parents=True, exist_ok=True)
    (APPDATA / "Remote.cfg").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n  <Enabled>true</Enabled>\n  <ListenIP>127.0.0.1</ListenIP>\n'
        f"  <ListenPort>{port}</ListenPort>\n  <AdminPassword>SpaceEngineers</AdminPassword>\n</PluginConfig>\n"
    )
    # Options it lacks keep their defaults
    settings = "".join(f"<{k}>{v}</{k}>" for k, v in (o.split("=", 1) for o in options))
    (APPDATA / "Storage/Performance.cfg").write_text(
        f'<?xml version="1.0" encoding="utf-8"?>\n<Config>{settings}</Config>\n'
    )

    target = APPDATA / "Saves/tests" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        if not path.exists():
            continue
        text = path.read_text(encoding="utf-8")
        text = re.sub(
            r"<OnlineMode>[^<]*</OnlineMode>", "<OnlineMode>OFFLINE</OnlineMode>", text
        )
        text = re.sub(
            r"<AutoSaveInMinutes>\d+</AutoSaveInMinutes>",
            "<AutoSaveInMinutes>0</AutoSaveInMinutes>",
            text,
        )
        path.write_text(text, encoding="utf-8")
    for old in APPDATA.glob("*.log"):
        old.unlink()
    return target, port


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--tag", required=True)
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--seconds", type=int, default=120)
    ap.add_argument("--check", type=int, default=0)
    ap.add_argument("--checks", type=int, default=0)
    ap.add_argument("--stir", type=int, default=0)
    ap.add_argument("--warmup", type=int, default=1200)
    ap.add_argument("--cpus", default=None)
    ap.add_argument("--ram", default="6")
    args = ap.parse_args()

    sys.path.insert(0, str(REMOTE / "skills/se-remote"))
    from se_remote import RemoteAPI

    out = rig.ROOT.parent / f"{rig.TASK}-c0-runs" / args.tag
    shutil.rmtree(out, ignore_errors=True)
    out.mkdir(parents=True)

    target, port = prepare(args.world.resolve(), args.option)
    launch = [
        str(PULSAR / "Interim.bin"),
        "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
        "--no-steam", "-appdata", str(APPDATA), "--quality", "minimal", "--resolution", "640x480",
        "--no-audio", "--headless", "--no-render", "--client-id", str(76561199500010000 + 10 * rig.SLOT),
    ]  # fmt: skip
    if "BIN64" in os.environ:
        launch += ["-bin64", os.environ["BIN64"]]
    if args.cpus:
        launch = ["taskset", "-c", args.cpus, *launch]
    started = time.monotonic()
    process = subprocess.Popen(
        [str(rig.PARALLEL / "run-test.sh"), "se1", args.ram, "--", *launch],
        cwd=PULSAR,
        env={
            **os.environ,
            "PULSAR_NO_RENDER": "true",
            "DSSKIPS_PROBE_DIR": str(out),
            "DSSKIPS_PROBE_CHECK": str(args.check),
            "DSSKIPS_PROBE_CHECKS": str(args.checks),
            "DSSKIPS_PROBE_STIR": str(args.stir),
            "DSSKIPS_PROBE_WARMUP": str(args.warmup),
        },
        stdout=open(out / "launch.out", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    ticks = out / "ticks.log"
    compare = out / "check.log"
    wanted = args.seconds // 10
    try:
        api = RemoteAPI(
            f"http://127.0.0.1:{port}", username="admin", password="SpaceEngineers"
        )
        deadline = started + 1800
        while time.monotonic() < deadline and process.poll() is None:
            try:
                api.ping()
                break
            except Exception:  # noqa: BLE001
                time.sleep(2)
        try:
            api.load(str(target))
        except Exception:  # noqa: BLE001 -- the load outlives the HTTP timeout
            pass
        deadline = time.monotonic() + 1800 + args.seconds
        while time.monotonic() < deadline and process.poll() is None:
            lines = ticks.read_text().splitlines() if ticks.exists() else []
            passes_done = not args.checks or (
                compare.exists() and "done" in compare.read_text()
            )
            if len(lines) >= wanted and passes_done:
                break
            # An XML-only save stops on a message box asking to load it from XML; Enter accepts
            try:
                if (
                    not api.get_state().get("ready")
                    and api.get_focused_screen().get("type") == "MyGuiScreenMessageBox"
                ):
                    api.key("Enter")
            except Exception:  # noqa: BLE001 -- no screen or no API yet
                pass
            time.sleep(5)
    finally:
        # The game may outlive the launcher in its process group
        try:
            os.killpg(process.pid, signal.SIGTERM)
            process.wait(60)
        except ProcessLookupError:
            pass
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGKILL)
        for log in APPDATA.glob("*.log"):
            shutil.copy(log, out / log.name)

    if compare.exists():
        print(
            "\n".join(
                l for l in compare.read_text().splitlines() if not l.startswith("pass ")
            )
        )
    lines = ticks.read_text().splitlines() if ticks.exists() else []
    print(f"{len(lines)} tick lines in {out} after {time.monotonic() - started:.0f} s")
    return 0 if lines else 1


if __name__ == "__main__":
    sys.exit(main())
