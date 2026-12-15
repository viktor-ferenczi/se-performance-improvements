"""Isolated Magnetar IGC probe. Set PATCH_SLOT to a claimed slot, then run with count, off or on."""

import argparse
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent / "PatchCheck"))
import rig


def main(mode):
    run = (
        rig.ROOT / ("igc-workers" if os.getenv("IGC_WORKERS") == "1" else "igc") / mode
    )
    shutil.rmtree(run, ignore_errors=True)
    plugins = [
        (
            rig.WORKSPACE / "se1/direct-transport",
            "DirectTransportServer.xml",
            "direct-transport",
        ),
        (rig.REPO, *rig.PERFORMANCE["server"]),
        (HERE, "IgcProbe.xml", "igc-probe"),
    ]
    command = rig.prepare_server(
        run, plugins, rig.DS / "Content/CustomWorlds/Empty World"
    )
    workers = ""
    if os.getenv("IGC_WORKERS") == "1":
        workers = """<FixScriptCounter>true</FixScriptCounter>
        <FixScriptProxies>true</FixScriptProxies><FixScriptScheduler>true</FixScriptScheduler>
        <ScriptThreadCountMode>Manual</ScriptThreadCountMode><ScriptThreadCount>4</ScriptThreadCount>
        <ScriptSoftLimitMs>50</ScriptSoftLimitMs>"""
    (run / "data/Performance.cfg").write_text(
        f'<PerformanceConfig><CacheFactionTagHashes>{str(mode=="on").lower()}</CacheFactionTagHashes>{workers}</PerformanceConfig>'
    )
    log = run / "launch.log"
    proc = subprocess.Popen(
        [str(rig.PARALLEL / "run-bench.sh"), "se1", "6", "--", *command],
        cwd=rig.MAGNETAR,
        env={**os.environ, "SE_DIRECT_TRANSPORT": "1", "IGC_PROBE": mode},
        stdout=open(log, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    try:
        until = time.monotonic() + 360
        while time.monotonic() < until:
            text = log.read_text(errors="replace")
            lines = [s for s in text.splitlines() if "IgcProbe:" in s]
            if (
                any("DONE" in s or "ERROR" in s for s in lines)
                or proc.poll() is not None
                or rig.scan(run)[1]
                or "Failed to build" in text
            ):
                break
            time.sleep(3)
    finally:
        rig.stop(proc.pid, run)
    print(*lines, sep="\n")
    print(run)
    return 0 if any("DONE" in s for s in lines) else 1


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("count", "off", "on"))
    sys.exit(main(parser.parse_args().mode))
