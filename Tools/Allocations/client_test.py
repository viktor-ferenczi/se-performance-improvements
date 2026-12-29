"""Allocation rig, client side (SE-2589): loads a world offline on a headless, isolated Pulsar
client (Interim, .NET 10) with the allocation probe and, unless --vanilla, the client plugin of
this checkout. In an offline game the client is the server too, so this covers the client and
the server code it runs. Prints the probe's figures per tick; --trace then records a
dotnet-trace gc-verbose profile for AllocReport.

    ALLOC_SLOT=60 python3 client_test.py <world dir> --label NAME [--vanilla] [--option NAME=VALUE]
                                         [--warmup TICKS] [--ticks TICKS] [--trace SECONDS]

Needs the Remote plugin checkout (REMOTE_REPO, default se1/plugins/remote) for loading the world,
and httpx for its client (uv run --no-project --with httpx python3 client_test.py ...). BIN64
names the game's Bin64 folder on hosts without a Steam client. Results go to
~/.se-test/<task>-c0-data/results/<label>.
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
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import rig  # noqa: E402

HOME = rig.HOME
REMOTE = Path(os.environ.get("REMOTE_REPO", rig.WORKSPACE / "se1/plugins/remote"))
PULSAR = HOME / f".se-test/{rig.TASK}-c0"
APPDATA = HOME / f".se-test/{rig.TASK}-c0-data"
PROBE_DIR = APPDATA / "probe"
PERFORMANCE_CLIENT_ID = "viktor-ferenczi/se-performance-improvements"


def prepare(world: Path, performance: bool, options: list[str]) -> tuple[Path, int]:
    if not (PULSAR / "Interim.bin").exists():
        subprocess.run(
            [
                str(
                    rig.WORKSPACE
                    / "testing/pulsar-dev-instances/new-pulsar-instance.sh"
                ),
                str(PULSAR),
                str(HOME / ".config/Pulsar"),
            ],
            check=True,
            stdout=subprocess.DEVNULL,
        )
    legacy = PULSAR / "Legacy"
    sources = legacy / "Sources/sources.xml"
    # A Pulsar install that never ran the Legacy edition has no sources yet. The core plugins
    # (dotnet-compat, linux-compat) come from Pulsar Hub.
    if not sources.exists():
        sources.parent.mkdir(parents=True, exist_ok=True)
        sources.write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<SourcesConfig><ShowWarning>false</ShowWarning>'
            "<LocalHubSources /><RemoteHubSources><RemoteHub><Name>Pulsar Hub</Name>"
            "<Repo>CometWorks/se1-pulsar-hub</Repo><Branch>main</Branch><Enabled>true</Enabled>"
            "<Trusted>true</Trusted></RemoteHub></RemoteHubSources><RemotePluginSources />"
            "<LocalPluginSources /><ModSources /></SourcesConfig>\n"
        )
    rig.register_source(sources, "remote", REMOTE, "Remote.xml")
    rig.register_source(sources, "performance", rig.REPO, "PerformanceClient.xml")
    rig.register_source(sources, "alloc-probe", HERE / "probe-plugin", "AllocProbe.xml")
    ids = ["remote", "alloc-probe"] + ([PERFORMANCE_CLIENT_ID] if performance else [])
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    (legacy / "Profiles").mkdir(exist_ok=True)
    (legacy / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        f'xmlns:xsd="http://www.w3.org/2001/XMLSchema"><Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>'
        "<Local /><Mods /></Profile>\n"
    )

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
    game_cfg = APPDATA / "SpaceEngineers.cfg"
    if not game_cfg.exists():
        shutil.copy(
            os.environ.get(
                "GAME_CFG", HOME / ".config/SpaceEngineers/SpaceEngineers.cfg"
            ),
            game_cfg,
        )
    # Experimental mode for modded worlds; no first-run screens (GDPR, welcome) over the game's
    # message boxes
    text = game_cfg.read_text()
    for key, value in {
        "ExperimentalMode": "true",
        "FirstTimeRun": "False",
        "WelcomeScreenCurrentStatus": "1",
        "GDPRConsent": "False",
        "GDPRConsentSentUpdated": "True",
        "GoodBotHints": "False",
    }.items():
        text, count = re.subn(
            rf"(<Key>{key}</Key>\s*<Value>\s*<Value[^>]*>)[^<]*(</Value>)",
            lambda m: m.group(1) + value + m.group(2),
            text,
        )
        if not count:
            text = text.replace(
                "<dictionary>",
                f"<dictionary><item><Key>{key}</Key><Value>"
                f'<Value xsi:type="xsd:string">{value}</Value></Value></item>',
                1,
            )
    game_cfg.write_text(text)

    target = APPDATA / "Saves/tests" / world.name
    shutil.rmtree(target, ignore_errors=True)
    shutil.copytree(world, target)
    for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
        path = target / name
        if path.exists():
            path.write_text(
                re.sub(
                    r"<OnlineMode>[^<]*</OnlineMode>",
                    "<OnlineMode>OFFLINE</OnlineMode>",
                    path.read_text(),
                )
            )
    for old in APPDATA.glob("*.log"):
        old.unlink()
    return target, port


def client_pids() -> list[int]:
    pids = []
    for proc in Path("/proc").iterdir():
        try:
            if (
                proc.name.isdigit()
                and str(APPDATA).encode() in (proc / "cmdline").read_bytes()
            ):
                pids.append(int(proc.name))
        except OSError:
            pass
    return pids


def trace(seconds: int, out: Path) -> None:
    sockets = {
        p.name.split("-")[2] for p in Path("/tmp").glob("dotnet-diagnostic-*-socket")
    }
    pids = [p for p in client_pids() if str(p) in sockets]
    if not pids:
        print("trace: no .NET process of the client found")
        return
    subprocess.run(
        [rig.DOTNET_TRACE, "collect", "-p", str(pids[-1]), "--profile", "gc-verbose",
         "--duration", f"00:00:{seconds // 60:02}:{seconds % 60:02}", "-o", str(out)],
        stdout=subprocess.DEVNULL,
        check=False,
    )  # fmt: skip


def probe_has(text: str) -> bool:
    log = PROBE_DIR / "probe.log"
    return log.exists() and text in log.read_text(errors="replace")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("world", type=Path)
    ap.add_argument("--label", required=True)
    ap.add_argument("--vanilla", action="store_true")
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--warmup", type=int, default=3600)
    ap.add_argument("--ticks", type=int, default=7200)
    ap.add_argument("--trace", type=int, default=0)
    ap.add_argument("--ram", default="6")
    args = ap.parse_args()

    sys.path.insert(0, str(REMOTE / "skills/se-remote"))
    from se_remote import RemoteAPI

    target, port = prepare(args.world.resolve(), not args.vanilla, args.option)
    shutil.rmtree(PROBE_DIR, ignore_errors=True)
    PROBE_DIR.mkdir(parents=True)
    launch = [
        str(PULSAR / "Interim.bin"),
        "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
        "--no-steam", "-appdata", str(APPDATA), "--quality", "minimal", "--resolution", "640x480",
        "--no-audio", "--headless", "--no-render", "--client-id", str(76561199500010000 + 10 * rig.SLOT),
    ]  # fmt: skip
    # Hosts without a Steam client have no libraryfolders.vdf for Pulsar to find the game in
    if "BIN64" in os.environ:
        launch += ["-bin64", os.environ["BIN64"]]
    runner = rig.PARALLEL / "run-test.sh"
    started = time.monotonic()
    process = subprocess.Popen(
        [str(runner), "se1", args.ram, "--", *launch],
        cwd=PULSAR,
        env={
            **os.environ,
            "PULSAR_NO_RENDER": "true",
            "ALLOC_PROBE_DIR": str(PROBE_DIR),
            "ALLOC_PROBE_WARMUP": str(args.warmup),
            "ALLOC_PROBE_TICKS": str(args.ticks),
        },
        stdout=open(APPDATA / "launch.out", "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    done = False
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
        deadline = time.monotonic() + 1800
        while (
            not (done := probe_has("DONE"))
            and time.monotonic() < deadline
            and process.poll() is None
        ):
            # An XML-only save stops on an INFO box ("file format of this world is outdated")
            try:
                if (
                    not api.get_state().get("ready")
                    and api.get_focused_screen().get("type") == "MyGuiScreenMessageBox"
                ):
                    api.control_click("OK")
            except Exception:  # noqa: BLE001 -- no screen or no API yet
                pass
            time.sleep(5)
        if done and args.trace:
            trace(args.trace, PROBE_DIR / "trace.nettrace")
    finally:
        # The game may outlive the launcher in its process group
        try:
            os.killpg(process.pid, signal.SIGTERM)
            process.wait(60)
        except ProcessLookupError:
            pass
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGKILL)
        out = APPDATA / "results" / args.label
        shutil.rmtree(out, ignore_errors=True)
        shutil.copytree(PROBE_DIR, out)
        for log in APPDATA.glob("*.log"):
            shutil.copy(log, out / log.name)
    if not done:
        print(f"== {args.label}: CLIENT STOPPED OR TIMEOUT; see {out}")
        return 1
    print(f"== {args.label}: {rig.summary(out / 'result.tsv')}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
