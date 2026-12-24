"""SE-2584 JIT rig: loads a world on an isolated Magnetar server or an offline headless Pulsar
client (Linux, .NET 10), with the JIT probe and optionally the Performance plugin of this
checkout, records a dotnet-trace of the JIT, loader, GC suspension, contention and exception
events from process start until SECONDS after the world is ready, then prints the report of
analyze.cs.

    JIT_SLOT=<slot> python3 rig.py server|client <world dir> [--seconds 900] [--performance]
                                  [--option NAME=VALUE] [--bench] [--no-trace] [--ram GiB]
                                  [--cpus LIST] [--no-render] [--tour SECONDS]

--performance  adds the Performance plugin from this checkout (server or client plugin)
--option NAME=VALUE  sets a Performance config option (repeatable), the others keep their defaults
--bench     runs under run-bench.sh (alone on the machine) instead of run-test.sh; use it when the
            tick times matter, not only the JIT counts and methods
--cpus LIST pins the game and dotnet-trace to these CPUs (taskset -c), for example 0-11 for the
            performance cores of a hybrid CPU; timing runs use it together with --bench
--no-trace  only the probe: ticks.tsv and the probe.log summaries, no method names
--write-profile  makes the probe save the multicore JIT profile (Startup.profile) recorded from
            startup until the world is ready; the next run plays it back
--keep-profile   keeps the Startup.profile an earlier run left; by default it is deleted first,
            so a run doesn't depend on the one before
--spawn N   grid arrivals (SE-2586): the probe spawns N prefabs which bring block types new to the
            world, one every --spawn-every seconds (20) from --spawn-start seconds (60) after the
            world is ready; arrivals.py sums the game-thread JIT after each
--keep-method-list  keeps the method list (PrecompileMethods) an earlier run recorded; by
            default it is deleted first, so every run starts from the same state
--env NAME=VALUE  sets an environment variable for the game only (repeatable), for example
            DOTNET_TC_QuickJitForLoops=0 or DOTNET_TieredPGO=0 to try the runtime's JIT knobs
Grid adds (SE-2835):
--clone N   the probe adds copies of the N largest mechanical groups of the world again, each
            --clone-repeat times (3), with new entity ids, one every --spawn-every seconds from
            --spawn-start seconds after the world is ready, and closes each copy half way to the
            next add; --clone-path parallel (default, MyEntities.CreateFromObjectBuilderParallel
            as a paste does) or sync (CreateFromObjectBuilderAndAdd on the game thread)
--phases    the probe times the steps of a grid add per tick into phases.tsv (gridadd.py)
--sample    adds the CPU sampler to the trace (hitches.cs)
Stream (SE-2586): `rig.py stream <world> --spawn N --performance ...` runs a vanilla DS with
Direct Transport (DIRECT_TRANSPORT_REPO, default se1/direct-transport) and a headless client
that joins it. The server's probe spawns the prefabs above the client's player, so they stream
to the client; --performance and --option apply to the client. Results: the client's probe
folder (ticks, trace, report) and the server's (arrivals.tsv); compare with
arrivals.py LABEL=<client probe>,<server probe>.
Client only:
--no-render no rendering at all (by default it renders headless at minimal quality, so the render
            thread's JIT shows up too)
--tour S    a minute after the player spawned, teleports it next to the largest grids of the
            world, one every S seconds, round robin, as a stand-in for a player moving around; the
            player is made invulnerable first. tour.log in the results lists the stops.
The client's player is new to the world, so it spawns through the vanilla respawn screen first.
At the end the client quits through the game's Exit. On Linux no exit path saves the multicore
JIT profile (LinuxCompat kills the process), so --write-profile is the way to get one.

For other rigs built on this one (Tools/SchedulerBench):
--plugin ID=MANIFEST  also loads this source-only plugin (repeatable), on both sides of a stream
--locked    the caller already holds the test lock (run-bench.sh around several rigs): only wait
            for free RAM

Results go to ~/.se-test/<slot owner>-{ds0,c0-data}/probe: probe.log, ticks.tsv (JitInfo per
tick), trace.nettrace, and the analyze.cs output (report.md, methods.tsv, ticks.tsv).

The client needs the Remote plugin checkout (REMOTE_REPO, default se1/plugins/remote) to load the
world, and httpx (uv run --no-project --with httpx python3 rig.py client ...). BIN64 names the
game's Bin64 on hosts where Pulsar can't find it. MAGNETAR, DS64 and DS_CFG pick the Magnetar
install, the Dedicated Server and the SpaceEngineers-Dedicated.cfg template; PULSAR the Pulsar
install the client instance is cloned from. Nothing in them is written. CLIENT_QUALITY sets
the client's graphics preset (default minimal), CLIENT_MAX_FPS its frame rate limit.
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

HOME = Path.home()
HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]
WORKSPACE = Path(os.environ.get("SE_WORKSPACE", HOME / "ws/se"))
PARALLEL = WORKSPACE / "testing/parallel-test-work"
REMOTE = Path(os.environ.get("REMOTE_REPO", WORKSPACE / "se1/plugins/remote"))
DIRECT_TRANSPORT = Path(
    os.environ.get("DIRECT_TRANSPORT_REPO", WORKSPACE / "se1/direct-transport")
)
MAGNETAR = Path(os.environ.get("MAGNETAR", HOME / ".config/Magnetar"))
PULSAR_INSTALL = Path(os.environ.get("PULSAR", HOME / ".config/Pulsar"))
DS64 = Path(
    os.environ.get(
        "DS64",
        HOME
        / ".steam/steam/steamapps/common/SpaceEngineersDedicatedServer/DedicatedServer64",
    )
)
# Non-interactive ssh sessions lack ~/.dotnet/tools on PATH
DOTNET_TRACE = shutil.which("dotnet-trace") or str(HOME / ".dotnet/tools/dotnet-trace")
PERFORMANCE_SERVER_ID = "454B0F55-C727-4DAB-B1A9-5AE6050A0932"
PERFORMANCE_CLIENT_ID = "viktor-ferenczi/se-performance-improvements"

# JIT (0x10), loader (0x8, module paths), GC (0x1, runtime suspensions), contention (0x4000),
# exceptions (0x8000), compilation (0x1000000000, tiering) at verbose for the JIT method events.
# The verbose GC level adds GCAllocationTick, about one event per 100 KB allocated.
# The private provider's multicore JIT events (0x20000) say whether a ProfileOptimization profile
# was played back.
PROVIDERS = (
    "Microsoft-Windows-DotNETRuntime:0x100000C019:5,"
    "Microsoft-Windows-DotNETRuntimePrivate:0x20000:5,"
    "JitProbe:0xFFFFFFFF:4"
)
# --sample (SE-2835) adds the CPU sampler, about one stack per thread and millisecond
SAMPLER = ",Microsoft-DotNETCore-SampleProfiler:0:5"

SLOT = int(os.environ["JIT_SLOT"])
TASK = (HOME / f".se-test/slots/{SLOT}/owner").read_text().strip()
QUALITY = os.environ.get("CLIENT_QUALITY", "minimal")
PLUGINS: dict[str, Path] = {}  # --plugin: id to manifest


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


def register_plugins(sources: Path) -> list[str]:
    for id, manifest in PLUGINS.items():
        register_source(sources, id, manifest.parent, manifest.name)
    return list(PLUGINS)


def runner(args, ram: str) -> list[str]:
    if args.locked:
        # The guard waits for RAM, then this shell becomes the game
        guard = f'"{PARALLEL}/ram-guard.sh" {ram} && exec "$@"'
        return ["bash", "-c", guard, "bash"]
    script = "run-bench.sh" if args.bench else "run-test.sh"
    return [str(PARALLEL / script), "se1", ram, "--"]


def write_profile(folder: Path, ids: list[str]) -> None:
    folders = "".join(
        f"<LocalFolderConfig><Id>{i}</Id><DebugBuild>false</DebugBuild></LocalFolderConfig>"
        for i in ids
    )
    (folder / "Profiles").mkdir(exist_ok=True)
    (folder / "Profiles/Current.xml").write_text(
        '<?xml version="1.0" encoding="utf-8"?>\n'
        '<Profile xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
        'xmlns:xsd="http://www.w3.org/2001/XMLSchema">'
        f"<Name>Current</Name><GitHub /><DevFolder>{folders}</DevFolder>"
        "<Local /><Mods /></Profile>\n",
        encoding="utf-8",
    )


# A fresh config has ExperimentalMode off, and a modded world then stops on a message box. The
# others skip the screens a game shows on its first run (MySandboxGame.ShowIntroMessages), which a
# host whose game was never started by hand shows; GDPRConsent declines data sharing.
CLIENT_CFG = {
    "ExperimentalMode": "True",
    "FirstTimeRun": "False",
    "WelcomeScreenCurrentStatus": "1",
    "GDPRConsent": "False",
    "GDPRConsentSentUpdated": "True",
    "GoodBotHints": "False",
}


def set_game_cfg(path: Path, values: dict[str, str]) -> None:
    """Sets keys of a SpaceEngineers.cfg, adding the missing ones"""
    text = path.read_text(encoding="utf-8-sig")
    for key, value in values.items():
        pattern = rf"(<Key>{key}</Key>\s*<Value>\s*<Value[^>]*>)[^<]*(</Value>)"
        if re.search(pattern, text):
            text = re.sub(pattern, lambda m: m.group(1) + value + m.group(2), text)
        else:
            item = f'<item><Key>{key}</Key><Value><Value xsi:type="xsd:string">{value}</Value></Value></item>\n'
            text = text.replace("</dictionary>", item + "</dictionary>", 1)
    path.write_text(text, encoding="utf-8")


def performance_options(options: list[str]) -> str:
    return "".join(f"  <{k}>{v}</{k}>\n" for k, v in (o.split("=", 1) for o in options))


class Server:
    root = HOME / f".se-test/{TASK}-ds0"
    config = root / "magnetar"
    data = root / "data"
    probe = root / "probe"
    log = root / "server.log"
    data_root = data
    marker = str(config)

    direct_transport = False

    def configure(self, world: Path, performance: bool, options: list[str]) -> None:
        self.config.mkdir(parents=True, exist_ok=True)
        # Magnetar keeps a DevFolder build across runs even after its sources changed
        shutil.rmtree(self.config / "DevFolder", ignore_errors=True)
        if not (self.config / "Sources").exists():
            # A Magnetar unpacked for tests has no config folder; take the user's install's
            template = MAGNETAR / "Magnetar"
            if not template.exists():
                template = HOME / ".config/Magnetar/Magnetar"
            shutil.copytree(template / "Sources", self.config / "Sources")
            shutil.copy(template / "config.xml", self.config / "config.xml")
        sources = self.config / "Sources/sources.xml"
        # No DirectTransport: nobody joins, and the DS needs Steam to download the world's mods
        register_source(sources, "jit-probe", HERE / "probe-plugin", "JitProbe.xml")
        ids = ["jit-probe", *register_plugins(sources)]
        if self.direct_transport:
            register_source(
                sources,
                "direct-transport",
                DIRECT_TRANSPORT,
                "DirectTransportServer.xml",
            )
            ids.append("direct-transport")
        if performance:
            register_source(
                sources, PERFORMANCE_SERVER_ID, REPO, "PerformanceServer.xml"
            )
            ids.append(PERFORMANCE_SERVER_ID)
        write_profile(self.config, ids)

        target = self.data / "Saves" / world.name
        shutil.rmtree(target, ignore_errors=True)
        shutil.copytree(world, target)
        template = Path(
            os.environ.get(
                "DS_CFG",
                HOME / ".config/SpaceEngineersDedicated/SpaceEngineers-Dedicated.cfg",
            )
        )
        text = template.read_text(encoding="utf-8")
        for tag, value in {
            "IP": "127.0.0.1",
            "ServerPort": 28000 + 10 * SLOT,
            "SteamPort": 29000 + 10 * SLOT,
            "ServerName": "SE-2584 JIT rig",
            "WorldName": world.name,
            "PauseGameWhenEmpty": "false",
            "AutoRestartEnabled": "false",
            "IgnoreLastSession": "true",
            "RemoteApiEnabled": "false",
            "LoadWorld": target,
            # The DS applies its own session settings over the world's
            "EnableIngameScripts": "true",
            "ExperimentalMode": "true",
            "BlockLimitsEnabled": "NONE",
        }.items():
            text, count = re.subn(
                rf"<{tag}>.*?</{tag}>|<{tag} />",
                lambda _: f"<{tag}>{value}</{tag}>",
                text,
                flags=re.S,
            )
            assert count == 1, tag
        (self.data / "SpaceEngineers-Dedicated.cfg").write_text(text, encoding="utf-8")
        for old in self.data.glob("*.log"):
            old.unlink()
        # The server plugin reads <UserDataPath>/Performance.cfg
        (self.data / "Performance.cfg").write_text(
            f'<?xml version="1.0" encoding="utf-8"?>\n<PerformanceConfig>\n{performance_options(options)}</PerformanceConfig>\n'
        )

    def command(self) -> list[str]:
        return [
            str(MAGNETAR / "MagnetarInterim.bin"),
            "-multiInstance", "-stableLogs", "-noimplicitmod", "-consent", "deny",
            "-config", str(self.config), "-ds64", str(DS64), "-path", str(self.data),
        ]  # fmt: skip

    cwd = MAGNETAR

    @property
    def env(self) -> dict:
        return {"SE_DIRECT_TRANSPORT": "1"} if self.direct_transport else {}

    def load(self, process) -> None:
        pass  # the DS loads LoadWorld by itself


class Client:
    pulsar = HOME / f".se-test/{TASK}-c0"
    appdata = HOME / f".se-test/{TASK}-c0-data"
    root = appdata
    probe = appdata / "probe"
    data_root = appdata
    log = appdata / "launch.out"
    marker = str(appdata)
    port = 25000 + 10 * SLOT
    target: Path
    render = True
    stops: list = []
    # rig.py stream: joins the slot's server over Direct Transport instead of loading a world
    join = False

    def stage_mods(self, sandbox: Path) -> None:
        """The client has no Steam login, so Remote loads the world's mods from <appdata>/Mods;
        they come from the Workshop folder or the downloads of a server run in the same slot
        """
        mods = self.appdata / "Mods"
        mods.mkdir(exist_ok=True)
        sources = [
            HOME / ".steam/steam/steamapps/workshop/content/244850",
            Server.data / "content/244850",
        ]
        tree = ET.parse(sandbox)
        for item in tree.getroot().iter("ModItem"):
            name, id = item.findtext("Name"), item.findtext("PublishedFileId")
            found = [s / id for s in sources if (s / id).is_dir()]
            if not found:
                print(f"== mod {id} not found; run the server on this world first")
                continue
            link = mods / name
            if link.is_symlink():
                link.unlink()
            if not link.exists():
                link.symlink_to(found[0])

    def configure(self, world: Path, performance: bool, options: list[str]) -> None:
        if not (self.pulsar / "Interim.bin").exists():
            subprocess.run(
                [
                    str(
                        WORKSPACE
                        / "testing/pulsar-dev-instances/new-pulsar-instance.sh"
                    ),
                    str(self.pulsar),
                    str(PULSAR_INSTALL),
                ],
                check=True,
                stdout=subprocess.DEVNULL,
            )
        legacy = self.pulsar / "Legacy"
        sources = legacy / "Sources/sources.xml"
        # A Pulsar install that never ran the Legacy edition has no sources yet. The core
        # plugins (dotnet-compat, linux-compat) come from PluginHub.
        if not sources.exists():
            sources.parent.mkdir(parents=True, exist_ok=True)
            sources.write_text(
                '<?xml version="1.0" encoding="utf-8"?>\n<SourcesConfig><ShowWarning>false</ShowWarning>'
                "<LocalHubSources /><RemoteHubSources><RemoteHub><Name>PluginHub</Name>"
                "<Repo>StarCpt/PluginHub</Repo><Branch>main</Branch><Enabled>true</Enabled>"
                "<Trusted>true</Trusted></RemoteHub></RemoteHubSources><RemotePluginSources />"
                "<LocalPluginSources /><ModSources /></SourcesConfig>\n"
            )
        register_source(sources, "remote", REMOTE, "Remote.xml")
        register_source(sources, "jit-probe", HERE / "probe-plugin", "JitProbe.xml")
        ids = ["remote", "jit-probe", *register_plugins(sources)]
        if self.join:
            register_source(
                sources,
                "direct-transport",
                DIRECT_TRANSPORT,
                "DirectTransportClient.xml",
            )
            ids.append("direct-transport")
        if performance:
            register_source(sources, "performance", REPO, "PerformanceClient.xml")
            ids.append(PERFORMANCE_CLIENT_ID)
        write_profile(legacy, ids)

        (self.appdata / "Storage").mkdir(parents=True, exist_ok=True)
        (self.appdata / "Remote.cfg").write_text(
            '<?xml version="1.0" encoding="utf-8"?>\n<PluginConfig xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" '
            'xmlns:xsd="http://www.w3.org/2001/XMLSchema">\n  <Enabled>true</Enabled>\n  <ListenIP>127.0.0.1</ListenIP>\n'
            f"  <ListenPort>{self.port}</ListenPort>\n  <AdminPassword>SpaceEngineers</AdminPassword>\n</PluginConfig>\n"
        )
        settings = "".join(
            f"<{k}>{v}</{k}>" for k, v in (o.split("=", 1) for o in options)
        )
        (self.appdata / "Storage/Performance.cfg").write_text(
            f'<?xml version="1.0" encoding="utf-8"?>\n<Config>{settings}</Config>\n'
        )
        game_cfg = self.appdata / "SpaceEngineers.cfg"
        if not game_cfg.exists():
            shutil.copy(HOME / ".config/SpaceEngineers/SpaceEngineers.cfg", game_cfg)
        set_game_cfg(game_cfg, CLIENT_CFG)

        for old in self.appdata.glob("*.log"):
            old.unlink()
        if self.join:
            return

        self.target = self.appdata / "Saves/tests" / world.name
        shutil.rmtree(self.target, ignore_errors=True)
        shutil.copytree(world, self.target)
        for name in ("Sandbox.sbc", "Sandbox_config.sbc"):
            path = self.target / name
            if path.exists():
                path.write_text(
                    re.sub(
                        r"<OnlineMode>[^<]*</OnlineMode>",
                        "<OnlineMode>OFFLINE</OnlineMode>",
                        path.read_text(),
                    )
                )
        self.stops = tour_stops(self.target / "SANDBOX_0_0_0_.sbs")
        self.stage_mods(self.target / "Sandbox.sbc")
        for old in self.appdata.glob("*.log"):
            old.unlink()

    def command(self) -> list[str]:
        launch = [
            str(PARALLEL / "no-steam-home.sh"), "--", str(self.pulsar / "Interim.bin"),
            "-multiInstance", "-lazySteam", "-noprompt", "-noupdate", "-nosplash", "-stablelogs", "-sources",
            "--no-steam", "-appdata", str(self.appdata), "--quality", QUALITY, "--resolution", "640x480",
            "--no-audio", "--headless", "--client-id", str(76561199500010000 + 10 * SLOT),
        ]  # fmt: skip
        if not self.render:
            launch.append("--no-render")
        elif "CLIENT_MAX_FPS" in os.environ:
            launch += ["--max-fps", os.environ["CLIENT_MAX_FPS"]]
        if self.join:
            launch += ["--connect", f"127.0.0.1:{28000 + 10 * SLOT}"]
        # Hosts without a Steam client have no libraryfolders.vdf for Pulsar to find the game in
        if "BIN64" in os.environ:
            launch += ["-bin64", os.environ["BIN64"]]
        return launch

    @property
    def cwd(self) -> Path:
        return self.pulsar

    @property
    def env(self) -> dict:
        return {} if self.render else {"PULSAR_NO_RENDER": "true"}

    def load(self, process) -> None:
        sys.path.insert(0, str(REMOTE / "skills/se-remote"))
        from se_remote import RemoteAPI

        api = RemoteAPI(
            f"http://127.0.0.1:{self.port}", username="admin", password="SpaceEngineers"
        )
        deadline = time.monotonic() + 1800
        while time.monotonic() < deadline and process.poll() is None:
            try:
                api.ping()
                break
            except Exception:  # noqa: BLE001
                time.sleep(2)
        self.api = api
        if self.join:
            return
        try:
            api.load(str(self.target))
        except Exception:  # noqa: BLE001 -- the load outlives the HTTP timeout
            pass

    def spawn(self, timeout: float = 300) -> str:
        """Takes the new player through the vanilla respawn screen, as the cluster bench does"""
        deadline = time.monotonic() + timeout
        attempt = 0
        while time.monotonic() < deadline:
            try:
                medicals = [
                    s
                    for s in self.api.list_screens()
                    if s.get("type") == "MyGuiScreenMedicals"
                ]
                if not medicals:
                    state = self.api.get_character().get("state")
                    # A medical room or cryo spawn sits the player down; teleporting then would
                    # move the whole grid, so leave the seat (F) first
                    if state == "sitting":
                        self.api.key("F")
                    elif state and state != "dead":
                        return state
                else:
                    index = medicals[0]["index"]
                    controls = self.api.get_controls(index, depth=10) or []
                    table = next(
                        (
                            c["name"]
                            for c in controls
                            if c.get("type") == "MyGuiControlTable"
                            and c.get("properties", {}).get("rowsCount", 0) > 0
                        ),
                        None,
                    )
                    rows = (self.api.get_respawn_state() or {}).get("rowsCount", 0)
                    if table and rows:
                        # A respawn point can leave the button disabled while the suit row works
                        self.api.control_set(table, attempt % rows, screen=index)
                        attempt += 1
                        try:
                            self.api.control_click(text="Respawn", screen=index)
                        except Exception:  # noqa: BLE001 -- a joining player gets Join
                            self.api.control_click(text="Join", screen=index)
                    elif table:
                        # A new player joining a server picks a faction first: its table has
                        # the factions, and Join spawns the player
                        self.api.control_set(table, 0, screen=index)
                        self.api.control_click(text="Join", screen=index)
            except Exception:  # noqa: BLE001 -- screens come and go while spawning
                pass
            time.sleep(2)
        return "not spawned"

    def exit(self, process, timeout: float = 180) -> None:
        """Quits through the game's own Exit, without saving, as a player would. That path
        returns from Main, which is when the runtime writes the multicore JIT profile
        (ProfileOptimization/Startup.profile in the appdata); a killed client never writes it.
        """
        if not hasattr(self, "api"):
            return
        try:
            self.api.exit_game(force=True)
        except Exception:  # noqa: BLE001 -- no API, or the game went away mid-request
            return
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline and game_pids(self.marker):
            time.sleep(2)

    def poke(self) -> None:
        # An XML-only save stops on an INFO box ("file format of this world is outdated")
        try:
            if (
                not self.api.get_state().get("ready")
                and self.api.get_screen(0).get("type") == "MyGuiScreenMessageBox"
            ):
                self.api.control_click("OK")
        except Exception:  # noqa: BLE001 -- no screen or no API yet
            pass


GRID = '<MyObjectBuilder_EntityBase xsi:type="MyObjectBuilder_CubeGrid">'
POSITION = re.compile(r'<Position x="([^"]+)" y="([^"]+)" z="([^"]+)"')


def tour_stops(sbs: Path, count: int = 12) -> list[tuple[int, float, float, float]]:
    """The positions of the grids with the most blocks, largest first"""
    grids = []
    for chunk in sbs.read_text(encoding="utf-8", errors="replace").split(GRID)[1:]:
        # A chunk runs into the next entity when that one is no grid; the counts stay close
        position = POSITION.search(chunk)
        if position:
            grids.append(
                (
                    chunk.count("<MyObjectBuilder_CubeBlock "),
                    *map(float, position.groups()),
                )
            )
    stops = []
    for grid in sorted(grids, reverse=True):
        # Subgrids and docked ships share their main grid's place
        if all(
            sum((a - b) ** 2 for a, b in zip(grid[1:], stop[1:])) > 200**2
            for stop in stops
        ):
            stops.append(grid)
    return stops[:count]


def tour(client: "Client", seconds: int, end: float) -> None:
    """Teleports the player 60 m from each grid's origin in turn until end"""
    log = open(client.probe / "tour.log", "a")
    api = client.api
    try:
        api.set_admin_flag("invulnerable", True)
    except Exception as e:  # noqa: BLE001
        log.write(f"{time.time():.0f} invulnerable failed: {e}\n")
    stop = 0
    while time.monotonic() < end and client.stops and dotnet_pid(client.marker):
        blocks, x, y, z = client.stops[stop % len(client.stops)]
        try:
            api.character_teleport(x + 60, y + 60, z + 60)
            state = api.get_character().get("state")
        except Exception as e:  # noqa: BLE001
            state = f"error {e}"
        log.write(
            f"{time.time():.0f} stop {stop} grid of {blocks} blocks at {x:.0f} {y:.0f} {z:.0f}: {state}\n"
        )
        log.flush()
        stop += 1
        time.sleep(min(seconds, max(0, end - time.monotonic())))


def game_pids(marker: str) -> list[int]:
    """Every process whose command line names this rig's own config or appdata folder"""
    pids = []
    for proc in Path("/proc").iterdir():
        try:
            if (
                proc.name.isdigit()
                and marker.encode() in (proc / "cmdline").read_bytes()
            ):
                pids.append(int(proc.name))
        except OSError:
            pass
    return pids


def dotnet_pid(marker: str) -> int | None:
    sockets = {
        p.name.split("-")[2]
        for p in Path(os.environ.get("TMPDIR", "/tmp")).glob(
            "dotnet-diagnostic-*-socket"
        )
    }
    pids = [p for p in game_pids(marker) if str(p) in sockets]
    return pids[-1] if pids else None


def stop(group: int | None, marker: str) -> None:
    if group is not None:
        try:
            os.killpg(group, signal.SIGTERM)
        except ProcessLookupError:
            pass
    deadline = time.monotonic() + 60
    while game_pids(marker) and time.monotonic() < deadline:
        time.sleep(1)
    for pid in game_pids(marker):
        os.kill(pid, signal.SIGKILL)


def probe_log(target) -> str:
    path = target.probe / "probe.log"
    return path.read_text(errors="replace") if path.exists() else ""


def stream(args) -> int:
    """SE-2586: a vanilla DS with Direct Transport and the probe, and a headless client joined to
    it with the probe and optionally Performance. Once the client's player has spawned, the
    server's probe spawns the --spawn prefabs 1.5 km above it, so they stream to the client.
    The trace and the ticks are the client's; arrivals.py lines them up with the server's
    arrivals.tsv by the probes' ready_epoch.txt."""
    server, client = Server(), Client()
    server.direct_transport = True
    client.join = True
    client.render = not args.no_render
    for target in (server, client):
        stop(None, target.marker)
    server.configure(args.world.resolve(), False, [])
    client.configure(args.world.resolve(), args.performance, args.option)
    if not args.keep_method_list:
        for folder in client.data_root.rglob("PrecompiledMethods"):
            shutil.rmtree(folder, ignore_errors=True)
    for target in (server, client):
        shutil.rmtree(target.probe, ignore_errors=True)
        target.probe.mkdir(parents=True)

    pin = ["taskset", "-c", args.cpus] if args.cpus else []
    ram = args.ram or "6"

    def launch(target, env):
        return subprocess.Popen(
            [*runner(args, ram), *pin, *target.command()],
            cwd=target.cwd,
            env={
                **os.environ,
                **target.env,
                **dict(e.split("=", 1) for e in args.env),
                **env,
            },
            stdout=open(target.log, "w"),
            stderr=subprocess.STDOUT,
            stdin=subprocess.DEVNULL,
            start_new_session=True,
        )

    started = time.monotonic()
    result = "SERVER OR CLIENT STOPPED, OR TIMEOUT"
    tracer = None
    cli = None
    srv = launch(
        server,
        {
            "JIT_PROBE_DIR": str(server.probe),
            "JIT_PROBE_SPAWN": str(args.spawn),
            "JIT_PROBE_SPAWN_NEAR_PLAYER": "1",
            "JIT_PROBE_SPAWN_START": str(args.spawn_start),
            "JIT_PROBE_SPAWN_EVERY": str(args.spawn_every),
            **grid_add_env(args),
        },
    )
    try:
        deadline = time.monotonic() + 1800
        while "world ready" not in probe_log(server) and time.monotonic() < deadline:
            if srv.poll() is not None and not dotnet_pid(server.marker):
                break
            time.sleep(2)
        if "world ready" not in probe_log(server):
            print(f"== the server never got ready; see {server.log}")
            return 1
        cli = launch(
            client,
            {
                "JIT_PROBE_DIR": str(client.probe),
                "JIT_PROBE_SECONDS": str(args.seconds),
                "JIT_PROBE_GRIDS": "1",
                "JIT_PROBE_PHASES": "1" if args.phases else "0",
            },
        )
        pid = None
        while pid is None and time.monotonic() < deadline and cli.poll() is None:
            pid = dotnet_pid(client.marker)
            time.sleep(0.2)
        if pid is None:
            print(f"== the client never started; see {client.log}")
            return 1
        if not args.no_trace:
            tracer = subprocess.Popen(
                [
                    *pin, DOTNET_TRACE, "collect", "-p", str(pid), "--providers", providers(args),
                    "-o", str(client.probe / "trace.nettrace"),
                    "--stopping-event-provider-name", "JitProbe",
                    "--stopping-event-event-name", "Done",
                ],
                stdin=subprocess.DEVNULL,
                stdout=open(client.probe / "dotnet-trace.out", "w"),
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )  # fmt: skip
        client.load(cli)
        while "world ready" not in probe_log(client) and dotnet_pid(client.marker):
            if time.monotonic() > deadline:
                break
            client.poke()
            time.sleep(2)
        if "world ready" in probe_log(client):
            (client.probe / "tour.log").write_text(
                f"{time.time():.0f} spawn: {client.spawn()}\n"
            )
            while (
                "done after" not in probe_log(client)
                and dotnet_pid(client.marker)
                and dotnet_pid(server.marker)
            ):
                time.sleep(5)
            if "done after" in probe_log(client):
                result = "finished"
            if tracer is not None:
                try:
                    tracer.wait(600)
                except subprocess.TimeoutExpired:
                    pass
    finally:
        if tracer is not None and tracer.poll() is None:
            tracer.send_signal(signal.SIGINT)
            try:
                tracer.wait(300)
            except subprocess.TimeoutExpired:
                tracer.kill()
        if cli is not None:
            client.exit(cli)
            stop(cli.pid, client.marker)
        stop(srv.pid, server.marker)

    print(
        f"== {result} after {time.monotonic() - started:.0f} s; results in {client.probe} and {server.probe}"
    )
    print("-- server\n" + (probe_log(server) or "(no probe log)"))
    print("-- client\n" + (probe_log(client) or "(no probe log)"))
    trace = client.probe / "trace.nettrace"
    if trace.exists() and result == "finished":
        report = subprocess.run(
            ["dotnet", "run", str(HERE / "analyze.cs"), "--", str(trace), str(client.probe / "report")],
            capture_output=True,
            text=True,
        )  # fmt: skip
        print(report.stdout or report.stderr)
    return 0 if result == "finished" else 1


def providers(args) -> str:
    return PROVIDERS + (SAMPLER if args.sample else "")


def grid_add_env(args) -> dict[str, str]:
    """The probe's grid add settings (SE-2835) for the side that adds the grids"""
    return {
        "JIT_PROBE_PHASES": "1" if args.phases else "0",
        "JIT_PROBE_CLONE": str(args.clone),
        "JIT_PROBE_CLONE_REPEAT": str(args.clone_repeat),
        "JIT_PROBE_CLONE_PATH": args.clone_path,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("mode", choices=["server", "client", "stream"])
    ap.add_argument("world", type=Path)
    ap.add_argument("--seconds", type=int, default=900)
    ap.add_argument("--performance", action="store_true")
    ap.add_argument("--option", action="append", default=[])
    ap.add_argument("--bench", action="store_true")
    ap.add_argument("--cpus", help="CPU list for taskset -c, for example 0-11")
    ap.add_argument("--no-trace", action="store_true")
    ap.add_argument("--ram", default=None, help="GiB for the RAM guard (default 6)")
    ap.add_argument("--env", action="append", default=[])
    ap.add_argument("--write-profile", action="store_true")
    ap.add_argument("--keep-profile", action="store_true")
    ap.add_argument("--no-render", action="store_true")
    ap.add_argument("--tour", type=int, default=0)
    ap.add_argument("--spawn", type=int, default=0)
    ap.add_argument("--spawn-start", type=float, default=60)
    ap.add_argument("--spawn-every", type=float, default=20)
    ap.add_argument("--keep-method-list", action="store_true")
    ap.add_argument("--phases", action="store_true")
    ap.add_argument("--sample", action="store_true")
    ap.add_argument("--clone", type=int, default=0)
    ap.add_argument("--clone-repeat", type=int, default=3)
    ap.add_argument("--clone-path", choices=["parallel", "sync"], default="parallel")
    ap.add_argument("--plugin", action="append", default=[], metavar="ID=MANIFEST")
    ap.add_argument("--locked", action="store_true")
    args = ap.parse_args()
    for plugin in args.plugin:
        id, manifest = plugin.split("=", 1)
        PLUGINS[id] = Path(manifest).resolve()

    # The cleanup in the finally block below runs on SIGTERM too
    signal.signal(signal.SIGTERM, lambda *_: sys.exit(1))
    if args.mode == "stream":
        return stream(args)
    target = Server() if args.mode == "server" else Client()
    if isinstance(target, Client):
        target.render = not args.no_render
    stop(None, target.marker)
    target.configure(args.world.resolve(), args.performance, args.option)
    if not args.keep_profile:
        (target.data_root / "ProfileOptimization/Startup.profile").unlink(
            missing_ok=True
        )
    if not args.keep_method_list:
        for folder in target.data_root.rglob("PrecompiledMethods"):
            shutil.rmtree(folder, ignore_errors=True)
    shutil.rmtree(target.probe, ignore_errors=True)
    target.probe.mkdir(parents=True)

    pin = ["taskset", "-c", args.cpus] if args.cpus else []
    process = subprocess.Popen(
        [*runner(args, args.ram or "6"), *pin, *target.command()],
        cwd=target.cwd,
        env={
            **os.environ,
            **target.env,
            **dict(e.split("=", 1) for e in args.env),
            "JIT_PROBE_DIR": str(target.probe),
            "JIT_PROBE_SECONDS": str(args.seconds),
            "JIT_PROBE_WRITE_PROFILE": "1" if args.write_profile else "0",
            "JIT_PROBE_SPAWN": str(args.spawn),
            "JIT_PROBE_SPAWN_START": str(args.spawn_start),
            "JIT_PROBE_SPAWN_EVERY": str(args.spawn_every),
            **grid_add_env(args),
        },
        stdout=open(target.log, "w"),
        stderr=subprocess.STDOUT,
        stdin=subprocess.DEVNULL,
        start_new_session=True,
    )
    started = time.monotonic()
    tracer = None
    result = "SERVER STOPPED OR TIMEOUT"
    try:
        # run-bench.sh may wait up to two hours for the machine, the RAM guard 30 minutes
        deadline = started + (7200 if args.bench else 1800)
        pid = None
        while pid is None and time.monotonic() < deadline and process.poll() is None:
            pid = dotnet_pid(target.marker)
            time.sleep(0.2)
        if pid is None:
            print(f"== the game never started; see {target.log}")
            return 1
        if not args.no_trace:
            tracer = subprocess.Popen(
                [
                    *pin,
                    DOTNET_TRACE,
                    "collect",
                    "-p",
                    str(pid),
                    "--providers",
                    providers(args),
                    "-o",
                    str(target.probe / "trace.nettrace"),
                    # The probe's Done event, --seconds after the world is ready, ends the
                    # session from inside; a SIGINT did not always stop it
                    "--stopping-event-provider-name",
                    "JitProbe",
                    "--stopping-event-event-name",
                    "Done",
                ],
                stdin=subprocess.DEVNULL,
                stdout=open(target.probe / "dotnet-trace.out", "w"),
                stderr=subprocess.STDOUT,
                start_new_session=True,
            )
        target.load(process)
        deadline = time.monotonic() + 1800
        while (
            "world ready" not in probe_log(target)
            and time.monotonic() < deadline
            and dotnet_pid(target.marker)
        ):
            if isinstance(target, Client):
                target.poke()
            time.sleep(2)
        if "world ready" in probe_log(target):
            end = time.monotonic() + args.seconds
            if isinstance(target, Client):
                (target.probe / "tour.log").write_text(
                    f"{time.time():.0f} spawn: {target.spawn()}\n"
                )
                if args.tour:
                    time.sleep(min(60, max(0, end - time.monotonic())))
                    tour(target, args.tour, end)
            # The probe counts the seconds from the world being ready on its own clock
            while "done after" not in probe_log(target) and dotnet_pid(target.marker):
                time.sleep(5)
            result = "finished" if dotnet_pid(target.marker) else "GAME EXITED"
            if tracer is not None:
                try:
                    tracer.wait(600)
                except subprocess.TimeoutExpired:
                    pass
    finally:
        if tracer is not None and tracer.poll() is None:
            # SIGINT ends the session cleanly, with the rundown that names the modules loaded
            # before the trace started
            tracer.send_signal(signal.SIGINT)
            try:
                tracer.wait(300)
            except subprocess.TimeoutExpired:
                tracer.kill()
        if isinstance(target, Client):
            target.exit(process)
        stop(process.pid, target.marker)

    print(
        f"== {result} after {time.monotonic() - started:.0f} s; results in {target.probe}"
    )
    print(probe_log(target) or "(no probe log)")
    trace = target.probe / "trace.nettrace"
    if trace.exists() and result == "finished":
        report = subprocess.run(
            [
                "dotnet",
                "run",
                str(HERE / "analyze.cs"),
                "--",
                str(trace),
                str(target.probe / "report"),
            ],
            capture_output=True,
            text=True,
        )
        print(report.stdout or report.stderr)
    return 0 if result == "finished" else 1


if __name__ == "__main__":
    sys.exit(main())
