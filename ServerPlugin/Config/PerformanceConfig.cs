using PluginSdk.Config;
using Shared.Config;
using Shared.Tools;

namespace ServerPlugin.Config;

// Server-side configuration, declared through Magnetar's PluginSdk. Admins edit
// it remotely via Quasar, which renders the UI from the layout declared below.
// It also implements the shared IPluginConfig so the Harmony patches in the
// Shared project gate on it via Plugin.Common.Config. INotifyPropertyChanged is
// provided by PluginSdk.Config.PluginConfig.
//
// The server defaults come from weighing each option's risk on a server against its
// gain (SE-635). Left OFF: the conveyor lookup cache, which has hung servers, and the
// two which change what players see or what mods find (LCD surface visibility,
// functional blocks in projected grids). The PB access fix is ON:
// after a faction or admin change it can serve the old access flags for up to two
// seconds. Everything else defaults ON, including the fixes which only trade eager
// work for lazy work or replace an algorithm with a faster one of the same result.
// The client defaults everything ON.
[Tab("general", caption: "General")]
[Tab("worldload", caption: "World load & networking")]
[Tab("simulation", caption: "Simulation")]
[Tab("restart", caption: "Requires server restart")]
[Tab("optional", caption: "Optional (off by default)")]
[Tab("scripts", caption: "Programmable blocks")]
[Tab("pbworker", caption: "PB on worker thread")]
[Section("core", parent: "general", caption: "Core")]
public class PerformanceConfig : PluginConfig, IPluginConfig
{
    // ---- Core -----------------------------------------------------------

    [BoolOption("Enable the plugin (all fixes)", Parent = "core")]
    public bool Enabled
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Collect runtime statistics and publish them to the control plane (small overhead)",
        Parent = "core"
    )]
    public bool CollectStatistics
    {
        get;
        set => SetField(ref field, value);
    } = true;

    // ---- World load & networking ---------------------------------------

    [BoolOption(
        "Disable conveyor updates during grid merge (MyCubeGrid.MergeGridInternal)",
        Parent = "worldload"
    )]
    public bool FixGridMerge
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Disable updates during grid paste (MyCubeGrid.PasteBlocksServer)",
        Parent = "worldload"
    )]
    public bool FixGridPaste
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Read the process memory size for the statistics once per second instead of on every frame",
        Parent = "worldload"
    )]
    public bool FixMemoryStats
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Eliminate long pauses on starting and stopping large worlds by disabling selected GC.Collect calls",
        Parent = "worldload"
    )]
    public bool FixGarbageCollection
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Disable resource updates while grids are being moved between groups",
        Parent = "worldload"
    )]
    public bool FixGridGroups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption("Cache compiled mods for faster world load", Parent = "worldload")]
    public bool CacheMods
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [StringOption(
        description: "Folder for compiled mods and programmable blocks. Use an absolute path or one relative to Storage. Takes effect on restart.",
        Parent = "restart"
    )]
    public string CompilationCacheRoot
    {
        get;
        set => SetField(ref field, value);
    } = PerformanceStorage.DefaultRoot;

    [BoolOption(
        "Run mod and programmable block compilation on worker threads",
        Parent = "worldload"
    )]
    public bool CompileOnWorkerThreads
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [IntOption(
        CompilationLimits.Min,
        CompilationLimits.Max,
        "Maximum concurrent mod and programmable block compilations when worker threads are enabled",
        Parent = "worldload"
    )]
    public int MaxConcurrentCompilations
    {
        get;
        set => SetField(ref field, CompilationLimits.Clamp(value));
    } = CompilationLimits.Default;

    [BoolOption(
        "Disable the collection of Mod API call statistics to eliminate the overhead",
        Parent = "worldload"
    )]
    public bool DisableModApiStatistics
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Decode planet maps and PNG textures with a newer ImageSharp than the game ships",
        Parent = "worldload"
    )]
    public bool UpgradeImageSharp
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Skip loading the vanilla asteroid voxel files on server start, they are loaded on first use instead (needs restart)",
        Parent = "worldload"
    )]
    public bool SkipVoxelPreload
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Load worlds, blueprints and definitions from XML faster by setting up the XML reader's name lookup once per file instead of once per block",
        Parent = "worldload"
    )]
    public bool FixXmlDeserialization
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Compile game methods on a worker thread once the world is ready, so the first spawn, save or fight does not stall the game while they compile. The list of methods is learned while the server runs and kept in the compilation cache",
        Parent = "worldload"
    )]
    public bool PrecompileMethods
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Compile the code of blocks new to the world on a worker thread while a grid is pasted, spawned or moved in, before it goes live, so the server does not stall compiling it",
        Parent = "worldload"
    )]
    public bool PrecompileArrivingGrids
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Build pasted and spawned grids on a thread of their own while the server goes on, instead of stopping the server until a large grid is built. Needs a restart.",
        Parent = "worldload"
    )]
    public bool BackgroundGridInit
    {
        get;
        set => SetField(ref field, value);
    } = false;

    // ---- Simulation -----------------------------------------------------

    // Every default here must be the same in every process. Quasar records the defaults in
    // its own process and each cluster node checks its own against them at startup, so a
    // default read from the environment or from the process kind stops every node (SE-1956).
    // A cluster turns sleep on through the value it stages in its profile.

    [BoolOption("Put stopped, supported grids to sleep", Parent = "simulation")]
    public bool SleepSupportedGrids
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [FloatOption(0.001f, 1000f, "Maximum linear speed for sleep (m/s)", Parent = "simulation")]
    public float SleepLinearSpeed
    {
        get;
        set => SetField(ref field, value);
    } = 0.1f;

    [FloatOption(0.001f, 1000f, "Maximum angular speed for sleep (rad/s)", Parent = "simulation")]
    public float SleepAngularSpeed
    {
        get;
        set => SetField(ref field, value);
    } = 0.05f;

    [FloatOption(
        0.001f,
        1000f,
        "Time the group must remain still (simulation seconds)",
        Parent = "simulation"
    )]
    public float SleepHoldSeconds
    {
        get;
        set => SetField(ref field, value);
    } = 2f;

    [BoolOption("Cache frequent recalculations in safe zones", Parent = "simulation")]
    public bool FixSafeZone
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Safe zones check the entities inside them every tick without looking each of them up by id",
        Parent = "simulation"
    )]
    public bool FixSafeZoneLoop
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Skip the sound emitter updates of blocks, the dedicated server plays no sound",
        Parent = "simulation"
    )]
    public bool FixDsSoundEmitters
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption("Cache the result of MyWindTurbine.IsInAtmosphere", Parent = "simulation")]
    public bool FixWindTurbine
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Skip the landing gear and magnetic plate lock search while nothing they could lock to is near them",
        Parent = "simulation"
    )]
    public bool FixLandingGear
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Drop changes of a solar panel's output smaller than the threshold below, so the power network recomputes its distribution less often. Turning on and going dark still count at once",
        Parent = "simulation"
    )]
    public bool FixSolarPanel
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [FloatOption(
        0.1f,
        10f,
        "Smallest change of a solar panel's output, in percent of its maximum, passed on to the power network",
        Parent = "simulation"
    )]
    public float SolarPanelThresholdPercent
    {
        get;
        set => SetField(ref field, value);
    } = 1f;

    [BoolOption(
        "Skip the physics query of a thruster flame's damage check while nothing it could damage is in the flame",
        Parent = "simulation"
    )]
    public bool FixThrusterDamage
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Reduce memory allocations in IMyStorageExtensions.GetMaterialAt",
        Parent = "simulation"
    )]
    public bool FixVoxel
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Compress planets off the game thread when sending them to clients (needs restart)",
        Parent = "simulation"
    )]
    public bool FixVoxelStream
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Ore detectors read only the voxels within their range, instead of the whole box around it",
        Parent = "simulation"
    )]
    public bool FixOreDetector
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Optimize frequent memory allocations in various parts of the game",
        Parent = "simulation"
    )]
    public bool FixMemory
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Suppress frequent calls to MyPlayerCollection.SendDirtyBlockLimits",
        Parent = "simulation"
    )]
    public bool FixBlockLimit
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Cache the result of MySafeZone.IsActionAllowed and MySessionComponentSafeZones.IsActionAllowedForSafezone for 2 seconds",
        Parent = "simulation"
    )]
    public bool FixSafeAction
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Disable tracking of wheel trails on the server, where they are not needed (trails are only visual)",
        Parent = "simulation"
    )]
    public bool FixWheelTrail
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "An inventory change recomputes the mass of only the blocks whose inventory changed, not of every inventory block on the grid",
        Parent = "simulation"
    )]
    public bool FixInventoryMass
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Deleting a large grid takes time in proportion to its block count, not to its square. The game removes the event handlers of its blocks one by one, copying the whole list each time; on a server one of these lists has every terminal block of the world",
        Parent = "simulation"
    )]
    public bool FixGridDelete
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Broadcast controllers look for the antennas of their grid when their info is read, not at every block added or removed. A large grid with many of both takes long to load otherwise",
        Parent = "simulation"
    )]
    public bool FixBroadcastController
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Large projections are deleted one per frame, not all in the frame after their projectors. A base with a dozen large blueprints stops the server for seconds otherwise",
        Parent = "simulation"
    )]
    public bool FixProjectionDelete
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Push apart two grids stuck inside each other after a collision, which costs most of the simulation speed while it lasts, like a ship rammed into a station in a safe zone without damage. Static grids never move",
        Parent = "simulation"
    )]
    public bool SeparateStuckGrids
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Push a grid stuck inside a planet or an asteroid out of it, which costs most of the simulation speed while it lasts, like a ship teleported into the ground or rammed into an asteroid in a safe zone without damage. Static grids never move",
        Parent = "simulation"
    )]
    public bool PushGridsOutOfVoxels
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Remove the dynamic grids that lie entirely inside a planet, like debris that fell through the surface and jitters near the planet's center, costing physics time on every step. Static grids stay",
        Parent = "simulation"
    )]
    public bool RemoveBuriedGrids
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [IntOption(1, 60, "Minutes between two sweeps for buried grids", Parent = "simulation")]
    public int BuriedGridSweepMinutes
    {
        get;
        set => SetField(ref field, value);
    } = 5;

    [BoolOption(
        "Of ships joined by locked connectors, only the strongest not being flown keeps its dampeners and gyros slowing the group down, so they don't fight the pilot's ship. No ship setting changes.",
        Parent = "simulation"
    )]
    public bool CalmConnectedShips
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Refresh the turret target groups in linear instead of quadratic time",
        Parent = "simulation"
    )]
    public bool FixTargetGroups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Refresh a radio antenna's broadcaster and receiver sets only when something in range changed, and at least once per second",
        Parent = "simulation"
    )]
    public bool FixAntennaRefresh
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Set aside the state sync of objects a client is still loading, instead of putting it back into the queue every tick",
        Parent = "simulation"
    )]
    public bool FixPendingStateSync
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [IntOption(
        ClusterPadding.Minimum,
        ClusterPadding.Vanilla,
        "Padding in meters around bodies when the game rebuilds physics clusters. Clients running Performance use this value for the multiplayer session.",
        Parent = "simulation"
    )]
    public int PhysicsClusterPadding
    {
        get;
        set => SetField(ref field, value);
    } = ClusterPadding.Default;

    // ---- Requires server restart ---------------------------------------

    [BoolOption("Faster MyClusterTree.ReorderClusters (needs restart)", Parent = "restart")]
    public bool FixPhysics
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Reserve the next terrain tile after a planet physics world expands (experimental, 500 m padding and 32+ grids only, needs restart). Incoming grids may join sooner.",
        Parent = "restart"
    )]
    public bool ReservePlanetClusterSpace
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "On cluster nodes, keep the game thread, the Havok workers and the parallel programmable block workers on the cores sharing one L3 cache. Prefer performance cores on hybrid CPUs. Requires restart.",
        Parent = "restart"
    )]
    public bool PinHavokThreads
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [EnumOption(
        "Auto uses two physics workers on cluster nodes. Standalone servers use the physical core count minus one, between two and six. Manual uses the count below. Game leaves sizing and placement to the engine. Requires restart.",
        Parent = "restart"
    )]
    public HavokThreadCountMode HavokThreadCountMode
    {
        get;
        set => SetField(ref field, value);
    } = HavokThreadCountMode.Auto;

    [IntOption(
        HavokThreads.Min,
        HavokThreads.Max,
        "Number of Havok worker threads used in the Manual mode; in the Auto mode it shows the number this machine gets. Havok caps the pool on its own (11 workers on a 16 core host), so a larger number stops making a difference (needs restart)",
        Parent = "restart"
    )]
    public int HavokThreadCount
    {
        get;
        set => SetField(ref field, value);
    } = HavokThreads.ServerDefault;

    [BoolOption(
        "Disable character footprint logic on the server side (needs restart)",
        Parent = "restart"
    )]
    public bool FixCharacter
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Reuse faction tag hashes during radio relay and ownership checks (needs restart)",
        Parent = "restart"
    )]
    public bool CacheFactionTagHashes
    {
        get;
        set => SetField(ref field, value);
    } = false;

    // ---- Optional (off by default) -------------------------------------

    [BoolOption(
        "Cache the result of MyCubeBlock.GetUserRelationToOwner and MyTerminalBlock.HasPlayerAccessReason",
        Parent = "optional"
    )]
    public bool FixAccess
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Disable UpdateVisibility of LCD surfaces on multiplayer servers (disable if LCDs flicker on clients)",
        Parent = "optional"
    )]
    public bool FixTextPanel
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption("Cache conveyor network lookups", Parent = "optional")]
    public bool FixConveyor
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Conveyor searches on several threads at once do not wait for each other on every conveyor endpoint",
        Parent = "simulation"
    )]
    public bool FixConveyorSearch
    {
        get;
        set => SetField(ref field, value);
    } = false;

    // Client only: the dedicated server has no toolbar updates
    public bool FixToolbar
    {
        get => false;
        set { }
    }

    [BoolOption(
        "Disable functional blocks in projected grids without affecting the blocks built from the projection",
        Parent = "optional"
    )]
    public bool FixProjection
    {
        get;
        set => SetField(ref field, value);
    } = false;

    // ---- Programmable blocks -------------------------------------------

    [BoolOption("Cache compiled in-game scripts (PB programs) to reduce lag", Parent = "scripts")]
    public bool CacheScripts
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Skip MyGridTerminalSystem.UpdateGridBlocksOwnership before a programmable block run when the owner, the blocks and their ownership have not changed since the last run (faction and admin changes are picked up within 2 seconds)",
        Parent = "scripts"
    )]
    public bool FixTerminal
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Give every thread its own programmable block instruction counter, so scripts can run on a worker thread (needs restart)",
        Parent = "scripts"
    )]
    public bool FixScriptCounter
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [FloatOption(
        0.1f,
        100f,
        "A programmable block script whose own code runs longer than this, in milliseconds, in 3 runs in a row is stopped; one slow run does not stop it. Needs the per-thread instruction counter",
        Parent = "scripts"
    )]
    public float ScriptSoftLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 10f;

    [FloatOption(
        0.1f,
        1000f,
        "Longest time a single programmable block run may take, in milliseconds; the game's own limit is 3000. A script over the limit is stopped like one over the instruction limit. Needs the per-thread instruction counter",
        Parent = "scripts"
    )]
    public float ScriptRunLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 100f;

    [FloatOption(
        0.1f,
        1000f,
        "Longest time each of the first 10 runs of a script the server loaded may take, in milliseconds: after a world load, a cluster handover or wake, or a paste, many scripts set themselves up again. Not for a recompile. The per-player limits do not count these runs, and once one of them ran over the limit above in a frame, the others that can wait are held to a later frame. Off at or under the limit above. Needs the per-thread instruction counter",
        Parent = "scripts"
    )]
    public float ScriptWakeRunLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 500f;

    [EnumOption(
        "Per-player programmable block time quota: Off does nothing; Report logs the PBs it would turn off; Enforce turns off a player's most expensive PBs of the frame when all their PBs together run longer than the limits below. The PB's detailed info says why and the owner gets a chat message. NPCs are not limited. Needs the per-thread instruction counter",
        Parent = "scripts"
    )]
    public ScriptPlayerQuotaMode ScriptPlayerQuota
    {
        get;
        set => SetField(ref field, value);
    } = ScriptPlayerQuotaMode.Off;

    [FloatOption(
        0.1f,
        100f,
        "Programmable block time per player and frame, in milliseconds, that turns off the player's most expensive PB when exceeded in 3 frames in a row",
        Parent = "scripts"
    )]
    public float ScriptPlayerSoftLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 10f;

    [FloatOption(
        0.1f,
        1000f,
        "Programmable block time per player and frame, in milliseconds, that turns off the player's most expensive PBs, the longest first, until the rest fits, when exceeded once. Not checked in a frame with a full garbage collection",
        Parent = "scripts"
    )]
    public float ScriptPlayerHardLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 100f;

    [BoolOption("Admins are not limited by the per-player PB time quota", Parent = "scripts")]
    public bool ScriptPlayerQuotaExemptAdmins
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Hand the programmable block scripts that could run on a worker thread proxy objects instead of the game objects they use, so their game calls can be checked and their writes delayed. Applies to scripts compiled or loaded afterwards",
        Parent = "scripts"
    )]
    public bool FixScriptProxies
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Hold the programmable block runs of a frame to the time budget below and delay the rest to later frames, the longest waiting first. Runs from timers, buttons and other scripts are not delayed, but count against the budget. Needs the per-thread instruction counter",
        Parent = "scripts"
    )]
    public bool FixScriptScheduler
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [FloatOption(
        0.1f,
        100f,
        "Programmable block time per frame, in milliseconds. A run starts only if the time used so far plus the longest of its last 10 run times fits",
        Parent = "scripts"
    )]
    public float ScriptFrameBudgetMs
    {
        get;
        set => SetField(ref field, value);
    } = 10f;

    [EnumOption(
        "Auto uses the physical core count minus one, between two and six threads, including the main thread. Cluster physics settings do not affect this budget. Manual uses the count below. Only scripts with proxies can run on workers.",
        Parent = "scripts"
    )]
    public ScriptThreadCountMode ScriptThreadCountMode
    {
        get;
        set => SetField(ref field, value);
    } = ScriptThreadCountMode.Auto;

    [IntOption(
        ScriptThreads.Min,
        ScriptThreads.Max,
        "Number of threads running programmable block scripts in the Manual mode, the main thread included",
        Parent = "scripts"
    )]
    public int ScriptThreadCount
    {
        get;
        set => SetField(ref field, value);
    } = ScriptThreads.ServerDefault;

    [BoolOption(
        "Scripts drawing sprites on LCDs (DrawFrame) may run on a worker thread. The sprites are collected on the worker and sent to the LCD on the main thread after the scripts ran. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainSprites
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts checking access to blocks and grids (CanAccess) may run on a worker thread. The checks read ownership the main thread prepares before the scripts run. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainAccess
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts reading terminal properties and actions (GetProperty, GetActionWithName, GetValue, SetValue, ApplyAction) may run on a worker thread. Lookups use per-thread lists, and values set and actions applied are made on the main thread after the scripts ran. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainTerminal
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts reading DetailedInfo of blocks may run on a worker thread. The game's shared number formatting buffer becomes per thread. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainDetailedInfo
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts using IGC (broadcast and unicast listeners and messages) may run on a worker thread. Listener registration and sends are serialized, messages are delivered as before. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainIgc
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts reading the artificial or total gravity of ship controllers and parachutes may run on a worker thread. The gravity generators are brought up to date on the main thread before the scripts run. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainGravity
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts reading turret, turret controller and sensor targets, camera raycasts, the nearest player of a remote control or the hacking state of blocks may run on a worker thread. Raycasts query the physics world from worker threads. Higher risk: off by default because it puts physics queries on worker threads. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainSensing
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Scripts moving items between inventories or checking conveyor connections (TransferItemTo, CanTransferItemTo, IsConnectedTo) may run on a worker thread. The moves are made on the main thread after the scripts ran. Higher risk: off by default because a script sees the old inventory contents until its next run, so a loop moving items until an inventory is empty would not end. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainTransfers
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [BoolOption(
        "Scripts running other programmable blocks (TryRun) may run on a worker thread. The other PB runs on the same thread if its script may run on a worker thread too and it is in the same grid group; otherwise TryRun returns false, as for a busy PB. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainTryRun
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Scripts using the inventory helper methods of terminal blocks (HasInventory, GetInventory, GetInventoryCount, Get/SetUseConveyorSystem) may run on a worker thread. Needs the PB frame budget and proxies with more than one PB thread",
        Parent = "pbworker"
    )]
    public bool ScriptOffMainInventory
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [BoolOption(
        "Log for each programmable block whether its script runs on the main thread or on a worker thread, and why: the game members that keep it on the main thread, or the PB on worker thread options it needs. Logged when a PB is first seen and when the decision changes. Off by default because it is only for diagnosing why a script stays on the main thread; it logs only on changes, so it can stay on",
        Parent = "pbworker"
    )]
    public bool ScriptLogThreadDecisions
    {
        get;
        set => SetField(ref field, value);
    } = false;
}
