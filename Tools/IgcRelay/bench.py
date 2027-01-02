"""Broadcasts between many drones (FixIgcBroadcasts, SE-3473) on an isolated Magnetar server.

    PATCH_SLOT=29 python3 bench.py cost|profile|check [--settings default|live] [--fix on|off|late|unguarded]

cost     CPU time of the delivery per frame with the fix off and on, in turns
profile  dotnet-trace of both, 20 drones, into the run folder
check    compares every answer with the game's own while antennas, owners, factions and grids change

--settings live adds the Performance options of a busy cluster that touch the same code. --fix off
runs the check with the option off, late turns it on in the running game, and unguarded removes the
patch that drops the shared answers before the message callbacks: that check passes only if it finds
their stale answers.
"""

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent / "PatchCheck")]
import rig
from settings import OPTIONS, performance_cfg


def server_pid(run):
    for pid in rig.processes(run):
        if Path(f"/proc/{pid}/comm").read_text().startswith("MagnetarInter"):
            return pid
    raise RuntimeError("No server process")


def trace(run, name):
    tool = str(Path.home() / ".dotnet/tools/dotnet-trace")
    out = run / f"{name}.nettrace"
    pid = server_pid(run)
    # run-bench.sh gives the server its own TMPDIR, which is where the diagnostics socket is
    values = Path(f"/proc/{pid}/environ").read_bytes().decode().split("\0")
    tmp = dict(v.split("=", 1) for v in values if "=" in v).get("TMPDIR", "/tmp")
    subprocess.run(
        [tool, "collect", "-p", str(pid), "--duration", "00:00:20",
         "--profile", "dotnet-sampled-thread-time", "-o", str(out)],
        check=True, stdout=subprocess.DEVNULL, env={**os.environ, "TMPDIR": tmp},
    )  # fmt: skip
    report = subprocess.run(
        [tool, "report", str(out), "topN", "-n", "400", "--inclusive"],
        capture_output=True, text=True,
    )  # fmt: skip
    (run / f"{name}.txt").write_text(report.stdout + report.stderr)


def main(mode, settings, fix):
    run = rig.ROOT / "igc-relay" / f"{mode}-{settings}-{fix}"
    shutil.rmtree(run, ignore_errors=True)
    plugins = [
        (rig.WORKSPACE / "se1/direct-transport", "DirectTransportServer.xml", "direct-transport"),
        (rig.REPO, *rig.PERFORMANCE["server"]),
        (HERE, "IgcRelay.xml", "igc-relay-probe"),
    ]  # fmt: skip
    command = rig.prepare_server(
        run, plugins, rig.DS / "Content/CustomWorlds/Empty World"
    )
    (run / "data/Performance.cfg").write_text(performance_cfg(settings, fix != "late"))
    log = run / "launch.log"
    runner = "run-test.sh" if mode == "check" else "run-bench.sh"
    proc = subprocess.Popen(
        [str(rig.PARALLEL / runner), "se1", "6", "--", *command],
        cwd=rig.MAGNETAR,
        env={
            **os.environ,
            "SE_DIRECT_TRANSPORT": "1",
            "IGC_RELAY": mode,
            "IGC_RELAY_FIX": fix,
        },
        stdout=open(log, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    traced = set()
    try:
        until = time.monotonic() + 4 * 3600
        while time.monotonic() < until:
            text = log.read_text(errors="replace")
            lines = [s for s in text.splitlines() if "IgcRelay:" in s]
            for turn in ("False", "True"):
                if turn not in traced and any(
                    f"profile fix={turn}" in s for s in lines
                ):
                    traced.add(turn)
                    trace(run, f"fix-{turn}")
            if (
                any("DONE" in s or "ERROR" in s for s in lines)
                or proc.poll() is not None
                or rig.scan(run)[1]
                or any(
                    "Failed to build" in info.read_text(errors="replace")
                    for info in (run / "magnetar").glob("info.log")
                )
            ):
                break
            time.sleep(3)
    finally:
        rig.stop(proc.pid, run)
    print(*lines, sep="\n")
    print(run)
    return 0 if any("DONE" in s for s in lines) else 1


if __name__ == "__main__":
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument("mode", choices=("cost", "profile", "check"))
    parser.add_argument("--settings", choices=OPTIONS, default="default")
    parser.add_argument(
        "--fix", choices=("on", "off", "late", "unguarded"), default="on"
    )
    args = parser.parse_args()
    sys.exit(main(args.mode, args.settings, args.fix))
