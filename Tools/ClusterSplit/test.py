"""Linux standalone Magnetar. PATCH_SLOT=<slot> python3 test.py off|on [capture files...]"""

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


def main(mode, captures, vanilla_gather):
    run = rig.ROOT / "split" / mode
    shutil.rmtree(run, ignore_errors=True)
    plugins = [
        (
            rig.WORKSPACE / "se1/direct-transport",
            "DirectTransportServer.xml",
            "direct-transport",
        ),
        (rig.REPO, *rig.PERFORMANCE["server"]),
        (HERE, "SplitProbe.xml", "cluster-split-probe"),
    ]
    command = rig.prepare_server(
        run, plugins, rig.DS / "Content/CustomWorlds/Empty World"
    )
    (run / "data/Performance.cfg").write_text(
        "<PerformanceConfig><PhysicsClusterPadding>500</PhysicsClusterPadding>"
        f"<FixPhysics>{str(not vanilla_gather).lower()}</FixPhysics>"
        f'<TryOtherClusterAxes>{str(mode=="on").lower()}</TryOtherClusterAxes></PerformanceConfig>'
    )
    log = run / "launch.log"
    proc = subprocess.Popen(
        [str(rig.PARALLEL / "run-bench.sh"), "se1", "6", "--", *command],
        cwd=rig.MAGNETAR,
        env={
            **os.environ,
            "SE_DIRECT_TRANSPORT": "1",
            "SPLIT_PROBE": mode,
            "SPLIT_CAPTURES": os.pathsep.join(str(p.resolve()) for p in captures),
        },
        stdout=open(log, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    try:
        until = time.monotonic() + 360
        while time.monotonic() < until:
            text = log.read_text(errors="replace")
            lines = [s for s in text.splitlines() if "SplitProbe:" in s]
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
    applied, conflict = rig.scan(run)
    print(f"{mode=} {vanilla_gather=} {applied=} {conflict=}")
    print(*lines, sep="\n")
    print(run)
    ok = (
        not conflict
        and any("Late" in phase for _, phase in applied)
        and any("DONE" in s for s in lines)
    )
    return 0 if ok else 1


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=("off", "on"))
    parser.add_argument("captures", nargs="*", type=Path)
    parser.add_argument(
        "--vanilla-gather",
        action="store_true",
        help="disable the independent FixPhysics patch",
    )
    args = parser.parse_args()
    sys.exit(main(args.mode, args.captures, args.vanilla_gather))
