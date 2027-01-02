"""Broadcasts over another node's grids (FixIgcBroadcasts, SE-3473) on two nodes of a cluster.

    cd CLUSTER_REPO/Test && .venv/bin/python PATH/TO/ghosts.py check|cost [--settings default|live] [--seconds 60]

Builds Performance from this checkout and loads it on the nodes in place of the hub's.

check: WA + node-1 + node-2, no client. --drones drones of each node stand in one line, 2 km apart, alternating between the
nodes. Two drones of one node are 4 km apart and their antennas reach 3 km at most, so they connect through a drone of
the other node only. All of them broadcast on one tag in every frame, while antennas, places and the relation of their
two factions change. Every answer is compared with the game's own:

  proxies  the other node's antennas are there as proxy antennas
  ghosts   the other node's grids are there as ghosts as well
  moves    drones go from node to node

cost: 10, 20 and 40 drones on each node, all in reach of each other and broadcasting in every frame. CPU time of the
delivery per frame with the fix off and on, with the other node's drones as proxy antennas and as ghosts.
"""

import argparse
import json
import os
import shutil
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[2]
sys.path[:0] = [os.getcwd(), str(HERE.parent)]
os.environ["CLUSTER_HUB_PLUGINS"] = (
    "bugfixes"  # before the bench reads it: no Performance from the hub
)
import bench as bench_module  # noqa: E402
from cluster import wait_until  # noqa: E402
from flip_scenario import CONFIG, N1, N2, node, row, units  # noqa: E402
from settings import OPTIONS, performance_cfg  # noqa: E402

NODES = (N1, N2)


def build(out: Path, name: str, project: Path, plugin_id: str, dlls: list[str]) -> Path:
    """A plugin as a local plugin folder for CLUSTER_EXTRA_PLUGINS"""
    host = bench_module.HOST
    folder = out / name
    subprocess.run(
        ["dotnet", "build", str(project), "-c", "Release", "--nologo", "-v", "q",
         f"-p:Dedicated64={host.ds64}", f"-p:Magnetar={host.magnetar}", "-o", str(out / f"build-{name}")],
        check=True,
    )  # fmt: skip
    folder.mkdir(parents=True, exist_ok=True)
    for dll in dlls:
        shutil.copy2(out / f"build-{name}" / dll, folder / dll)
    (folder / f"{name}.xml").write_text(
        '<?xml version="1.0"?>\n<PluginData xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        f'xsi:type="GitHubPlugin"><Id>{plugin_id}</Id><FriendlyName>{name}</FriendlyName>'
        f"<RepoId>local/{name}</RepoId><Commit>local</Commit><Runtimes>CoreCLR</Runtimes></PluginData>\n"
    )
    return folder


def start(bench, settings: str) -> None:
    bench.cluster.kill()
    bench.cluster.prepare(wipe=True)
    for name in (*NODES, "wa-1"):
        data = bench.run_root / f"{name}-data"
        data.mkdir(parents=True, exist_ok=True)
        (data / "Performance.cfg").write_text(performance_cfg(settings))
    bench.cluster.start([N1, N2, "wa-1"])
    bench.cluster.wait_ready(nodes=[N1, N2, "wa-1"])
    bench.cluster.handover_config(
        CONFIG | {"dormant.enabled": "false", "antenna.proxyColocationHideSeconds": "0"}
    )


def read(folder: Path, name: str) -> dict:
    path = folder / f"{name}.json"
    return json.loads(path.read_text()) if path.exists() else {}


def grids(bench, name: str) -> list[int]:
    rows = bench.cluster.get("/registry/units")
    return [r["Unit"] for r in rows if (r["Owner"] or {}).get("Node") == name]


def show_ghosts(bench, folder: Path, count: int) -> dict:
    """Each node shows the other's drones as ghosts"""
    owned = {
        name: wait_until(
            lambda: len(g := grids(bench, name)) >= count and g,
            120,
            f"{name} owns its drones as units",
        )
        for name in NODES
    }
    for source, target in (NODES, NODES[::-1]):
        for grid in owned[source]:
            node(
                bench,
                target,
                f"/ghost-watch?source={source}&grid={grid}&detail=full&keepIds=true",
                "POST",
            )
    for name in NODES:
        wait_until(
            lambda: read(folder, name).get("ghosts") == count,
            120,
            f"{name} shows the other node's drones as ghosts",
        )
    return owned


def cost(bench, args, folder: Path) -> None:
    start(bench, args.settings)
    owner = node(bench, N1, "/identity-test-create?name=QZA", "POST")["identityId"]
    node(
        bench,
        N1,
        f"/faction-test-create?founderId={owner}&tag=QZA&name=Relay-QZA",
        "POST",
    )

    def measure(label: str) -> None:
        for fix in (False, True, True, False):
            (
                (folder / "fix").touch()
                if fix
                else (folder / "fix").unlink(missing_ok=True)
            )
            time.sleep(4)
            before = {name: read(folder, name) for name in NODES}
            time.sleep(args.seconds)
            for name in NODES:
                was, now = before[name], read(folder, name)
                frames = now["passes"] - was["passes"]
                row_ = {
                    "msPerFrame": round((now["nanoseconds"] - was["nanoseconds"]) / 1e6 / frames, 4),
                    "walksPerFrame": round((now["walks"] - was["walks"]) / frames, 1),
                    "receivedPerFrame": round((now["received"] - was["received"]) / frames, 1),
                    "frames": frames,
                } | {key: now[key] for key in ("applied", "drones", "ghosts", "proxies")}  # fmt: skip
                print("COST", label, name, f"fix={fix}", json.dumps(row_), flush=True)
                bench.check(
                    f"{label}: {name} has the fix {'on' if fix else 'off'}",
                    now["applied"] == fix and row_["receivedPerFrame"] > 0,
                )

    for count in (10, 20, 40):
        for turn, name in enumerate(NODES):
            (folder / f"{name}.spawn").write_text(
                "".join(
                    f"{200 * (i % 20)} {2000 * turn + 200 * (i // 20)} {owner} 1 5000\n"
                    for i in range(count)
                )
            )
            wait_until(
                lambda: read(folder, name).get("drones") == count,
                120,
                f"{name} runs its drones",
            )
        time.sleep(4)
        measure(f"{count}+{count} proxies")
        show_ghosts(bench, folder, count)
        time.sleep(4)
        measure(f"{count}+{count} ghosts")
        for name in NODES:
            node(bench, name, "/ghost-watch?all=true", "DELETE")


def check(bench, args, folder: Path) -> None:
    start(bench, args.settings)

    def state(name: str) -> dict:
        return read(folder, name)

    owners, factions = [], []
    for i, tag in enumerate(("QZA", "QZB")):
        owner = node(bench, N1, f"/identity-test-create?name={tag}", "POST")[
            "identityId"
        ]
        node(
            bench,
            N1,
            f"/faction-test-create?founderId={owner}&tag={tag}&name=Relay-{tag}",
            "POST",
        )
        owners.append(owner)
    for name in NODES:
        status = wait_until(
            lambda: (
                s := node(bench, name, "/faction-test-status?tag=QZA&otherTag=QZB")
            )
            and s["relation"]
            and s,
            60,
            f"{name} has both factions",
        )
    print("factions", json.dumps(status)[:600], flush=True)

    for turn, name in enumerate(NODES):
        # Two drones of one faction follow each other in the line of both nodes
        lines = [
            f"{100000 + (2 * i + turn) * 2000} 0 {owners[i // 2 % 2]} 2 2500"
            for i in range(args.drones)
        ]
        (folder / f"{name}.spawn").write_text("\n".join(lines) + "\n")
    for name in NODES:
        wait_until(
            lambda: state(name).get("drones") == args.drones,
            120,
            f"{name} runs its drones",
        )

    def relation(turn: int) -> None:
        ids = [
            node(bench, N1, f"/faction-test-status?tag={t}").get("factionId")
            for t in ("QZA", "QZB")
        ]
        if all(ids):
            node(
                bench,
                N1,
                f"/faction-test-relation?fromFactionId={ids[0]}&toFactionId={ids[1]}"
                f"&reputation={1500 if turn % 2 else -1500}",
                "POST",
            )

    def phase(label: str, work=None) -> dict:
        before = {name: state(name) for name in NODES}
        end, turn = time.time() + args.seconds, 0
        while time.time() < end:
            relation(turn)
            if work:
                work(turn)
            turn += 1
            time.sleep(3)
        after = {name: state(name) for name in NODES}
        result = {}
        for name in NODES:
            was, now = before[name], after[name]
            row_ = {
                key: now[key] - was[key]
                for key in ("asked", "heard", "heardElsewhere", "changed", "inCallback", "wrong", "walks", "taken", "left")
            } | {key: now[key] for key in ("applied", "drones", "ghosts", "proxies")}  # fmt: skip
            result[name] = row_
            print(f"{label} {name} {json.dumps(row_)}", flush=True)
            bench.check(
                f"{label}: {name} gives the game's own answers",
                row_["wrong"] == 0 and row_["asked"] > 0,
                json.dumps(row_),
            )
            bench.check(
                f"{label}: {name} shares the walks",
                row_["applied"] == 1
                and 2 * (row_["walks"] - row_["inCallback"])
                < row_["asked"] - row_["inCallback"],
            )
            bench.check(
                f"{label}: {name}'s drones connect and the changes matter",
                min(row_["heardElsewhere"], row_["changed"], row_["inCallback"]) > 0,
            )
        return result

    phase("proxies")

    owned = show_ghosts(bench, folder, args.drones)
    phase("ghosts")

    line = [g for pair in zip(owned[N1], owned[N2]) for g in pair]

    def move(turn: int) -> None:
        grid = line[turn % len(line)]
        source = row(bench, grid)["Owner"]["Node"]
        target = N2 if source == N1 else N1
        grant = bench.cluster.post(
            f"/registry/units/grant?unit={grid}&target={target}"
        )["grant"]
        wait_until(
            lambda: units(bench, target, grid)["role"] == "shadow"
            and units(bench, target, grid)["epoch"] == grant,
            30,
            f"{target} holds the shadow of {grid}",
        )
        time.sleep(1)
        node(bench, source, f"/unit-flip?unit={grid}", "POST")
        wait_until(
            lambda: units(bench, target, grid)["role"] == "sim",
            30,
            f"{target} simulates {grid}",
        )

    moved = phase("moves", move)
    bench.check(
        "drones went to the other node and broadcast there",
        all(r["taken"] > 0 and r["left"] > 0 for r in moved.values()),
        json.dumps(moved),
    )


def main() -> int:
    parser = argparse.ArgumentParser(
        description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter
    )
    parser.add_argument("mode", choices=("check", "cost"))
    parser.add_argument("--settings", choices=OPTIONS, default="default")
    parser.add_argument("--drones", type=int, default=8, help="per node, check only")
    parser.add_argument("--seconds", type=int, help="per part; default 60, cost 15")
    args = parser.parse_args()
    args.seconds = args.seconds or {"check": 60, "cost": 15}[args.mode]
    label = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%SZ-igc-relay")
    results = bench_module.HOST.results / label
    folder = results / "igc-relay"
    folder.mkdir(parents=True, exist_ok=True)
    performance = build(
        folder,
        "Performance",
        REPO / "ServerPlugin/ServerPlugin.csproj",
        "454B0F55-C727-4DAB-B1A9-5AE6050A0932",
        ["Performance.dll", "SixLabors.ImageSharp.dll"],
    )
    probe = build(
        folder,
        "IgcRelay",
        HERE / "IgcRelay.csproj",
        "igc-relay-probe",
        ["IgcRelay.dll"],
    )
    os.environ |= {
        "IGC_RELAY": {"check": "ghosts", "cost": "ghostcost"}[args.mode],
        "IGC_RELAY_DIR": str(folder),
        "CLUSTER_EXTRA_PLUGINS": f"{performance},node:{probe}",
    }

    def run(bench):
        {"check": check, "cost": cost}[args.mode](bench, args, folder)

    run.regular_nodes = 2
    outcome = bench_module.run_scenario(
        run,
        "P2-IGC-RELAY",
        "SE-3473: broadcasts over another node's grids",
        "2",
        results,
    )
    for item in outcome.checks:
        print(
            ("PASS " if item.passed else "FAILED ")
            + f"{item.label} {str(item.detail or '')[:400]}"
        )
    print("PASS" if outcome.passed else f"FAIL {outcome.error or ''}")
    return 0 if outcome.passed else 1


if __name__ == "__main__":
    sys.exit(main())
