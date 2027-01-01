using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using ClientPlugin.Settings;
using ClientPlugin.Settings.Elements;
using Shared.Config;
using Shared.Tools;

namespace ClientPlugin;

// Client-side configuration, edited through the in-game settings dialog
// (see ClientPlugin/Settings). It implements the shared IPluginConfig so the
// Harmony patches in the Shared project can gate on it via Plugin.Common.Config.
//
// The options are grouped into the same sections as the server config
// (ServerPlugin.Config.PerformanceConfig), declared via [Separator] since the
// in-game dialog has no tabs. Unlike the server, the client defaults all fixes
// ON: a single player / offline player wants maximum performance, so there is
// no "off by default" qualifier on the Optional section here.
public class Config : IPluginConfig
{
    public readonly string Title = "Performance";

    [Separator("Core")]
    [Checkbox(description: "Enable the plugin (all fixes)")]
    public bool Enabled
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Collect runtime statistics",
        description: "Collects cache hit rates and conveyor call counts (small overhead). Turn off to eliminate the collection overhead."
    )]
    public bool CollectStatistics
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Separator("World load & networking")]
    [Checkbox(
        label: "Fix grid merge",
        description: "Disable conveyor updates during grid merge (MyCubeGrid.MergeGridInternal)"
    )]
    public bool FixGridMerge
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix grid paste",
        description: "Disable updates during grid paste (MyCubeGrid.PasteBlocksServer)"
    )]
    public bool FixGridPaste
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix memory statistics",
        description: "Reads the process memory size for the statistics once per second instead of on every frame (MyWindowsSystem.ProcessPrivateMemory)"
    )]
    public bool FixMemoryStats
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix garbage collection",
        description: "Eliminate long pauses on starting and stopping large worlds by disabling selected GC.Collect calls"
    )]
    public bool FixGarbageCollection
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix grid groups",
        description: "Disable resource updates while grids are being moved between groups"
    )]
    public bool FixGridGroups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Cache compiled mods",
        description: "Caches compiled mods for faster world load"
    )]
    public bool CacheMods
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Textbox(
        label: "Compilation cache root (restart)",
        description: "Folder for compiled mods and programmable blocks. Use an absolute path or one relative to Storage. Takes effect on restart."
    )]
    public string CompilationCacheRoot
    {
        get;
        set => SetField(ref field, value);
    } = PerformanceStorage.DefaultRoot;

    [Checkbox(
        label: "Compile on worker threads",
        description: "Run mod and programmable block compilation on worker threads"
    )]
    public bool CompileOnWorkerThreads
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Slider(
        CompilationLimits.Min,
        CompilationLimits.Max,
        1f,
        SliderAttribute.SliderType.Integer,
        label: "Concurrent compilations",
        description: "Maximum concurrent mod and programmable block compilations.",
        enabledBy: nameof(CompileOnWorkerThreads)
    )]
    public int MaxConcurrentCompilations
    {
        get;
        set => SetField(ref field, CompilationLimits.Clamp(value));
    } = CompilationLimits.Default;

    [Checkbox(
        label: "Disable Mod API statistics",
        description: "Disable the collection of Mod API call statistics to eliminate the overhead"
    )]
    public bool DisableModApiStatistics
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Faster image loading",
        description: "Decodes planet maps and PNG textures with a newer ImageSharp than the game ships"
    )]
    public bool UpgradeImageSharp
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Skip asteroid voxel preloading",
        description: "Skips loading the vanilla asteroid voxel files on game start, they are loaded on first use instead (needs restart)"
    )]
    public bool SkipVoxelPreload
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Faster XML loading",
        description: "Loads worlds, blueprints and definitions from XML faster by setting up the XML reader's name lookup once per file instead of once per block"
    )]
    public bool FixXmlDeserialization
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Precompile game methods",
        description: "Compiles game methods on a worker thread once the world is ready, so the first spawn, save or fight does not stall the game while they compile. The list of methods is learned while playing and kept in the compilation cache"
    )]
    public bool PrecompileMethods
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Precompile arriving grids",
        description: "Compiles the code of blocks new to the world on a worker thread while a grid streams in, is pasted or spawned, before it goes live, so the game does not stall compiling it"
    )]
    public bool PrecompileArrivingGrids
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Build pasted grids in the background (needs restart)",
        description: "Builds pasted and spawned grids on a thread of their own while the game goes on, instead of stopping the game until a large grid is built. Needs a restart."
    )]
    public bool BackgroundGridInit
    {
        get;
        set => SetField(ref field, value);
    } = true;

    // Client only: a dedicated server renders nothing
    [Checkbox(
        label: "Faster mesh lookups (needs restart)",
        description: "Fixes the hash codes of the renderer's mesh lookups, which are the same for every mesh. Shortens the freeze at the end of loading planets with extreme voxel quality. Needs a restart."
    )]
    public bool FixMeshLookups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Separator("Simulation")]
    [Checkbox(
        label: "Lower safe zone CPU load",
        description: "Caches frequent recalculations in safe zones"
    )]
    public bool FixSafeZone
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Faster safe zone entity checks",
        description: "Safe zones check the entities inside them every tick without looking each of them up by id"
    )]
    public bool FixSafeZoneLoop
    {
        get;
        set => SetField(ref field, value);
    } = true;

    // Server only: offline and hosted games play sound
    public bool FixDsSoundEmitters
    {
        get => false;
        set { }
    }

    [Checkbox(
        label: "Fix wind turbine performance",
        description: "Caches the result of MyWindTurbine.IsInAtmosphere"
    )]
    public bool FixWindTurbine
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Skip idle landing gear lock searches",
        description: "Skips the landing gear and magnetic plate lock search while nothing they could lock to is near them"
    )]
    public bool FixLandingGear
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fewer solar panel output updates",
        description: "Drops changes of a solar panel's output smaller than the threshold below, so the power network recomputes its distribution less often. Turning on and going dark still count at once."
    )]
    public bool FixSolarPanel
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Slider(
        0.1f,
        10f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "Solar output threshold",
        description: "Smallest change of a solar panel's output, in percent of its maximum, passed on to the power network",
        enabledBy: nameof(FixSolarPanel),
        unit: "%"
    )]
    public float SolarPanelThresholdPercent
    {
        get;
        set => SetField(ref field, value);
    } = 1f;

    [Checkbox(
        label: "Skip empty thruster flame damage checks",
        description: "Skips the physics query of a thruster flame's damage check while nothing it could damage is in the flame"
    )]
    public bool FixThrusterDamage
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix voxel performance",
        description: "Reduces memory allocations in IMyStorageExtensions.GetMaterialAt"
    )]
    public bool FixVoxel
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Send planets without a long freeze",
        description: "Compresses edited planets in the background when sending them to players joining your multiplayer game. Needs a restart."
    )]
    public bool FixVoxelStream
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Ore detector reads only its range",
        description: "Ore detectors read only the voxels within their range, instead of the whole box around it, about twice as much. Saves background CPU, mostly on planets."
    )]
    public bool FixOreDetector
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix frequent memory allocations",
        description: "Optimizes frequent memory allocations in various parts of the game"
    )]
    public bool FixMemory
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Less frequent sync of block counts",
        description: "Suppresses frequent calls to MyPlayerCollection.SendDirtyBlockLimits"
    )]
    public bool FixBlockLimit
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Cache actions allowed by the safe zone",
        description: "Caches the result of MySafeZone.IsActionAllowed and MySessionComponentSafeZones.IsActionAllowedForSafezone for 2 seconds"
    )]
    public bool FixSafeAction
    {
        get;
        set => SetField(ref field, value);
    } = true;

    // Server only
    public bool FixWheelTrail
    {
        get => false;
        set { }
    }

    [Checkbox(
        label: "Inventory mass updates",
        description: "An inventory change recomputes the mass of only the blocks whose inventory changed, not of every inventory block on the grid"
    )]
    public bool FixInventoryMass
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Deleting large grids",
        description: "Deleting a large grid takes time in proportion to its block count, not to its square"
    )]
    public bool FixGridDelete
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Deleting projections",
        description: "Large projections are deleted one per frame, not all at once with their projectors. They can stay visible a little longer"
    )]
    // Off: a projection stays visible until it is deleted, not yet looked at with rendering on
    public bool FixProjectionDelete
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Checkbox(
        label: "Separate stuck grids",
        description: "Pushes apart grids stuck inside each other after a collision, like a ship rammed into a station in a no-damage safe zone. Only in offline games and multiplayer games hosted by this client."
    )]
    public bool SeparateStuckGrids
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Push grids out of voxels",
        description: "Pushes a grid stuck inside a planet or an asteroid out of it, like a ship rammed into an asteroid in a no-damage safe zone. Only in offline games and multiplayer games hosted by this client."
    )]
    public bool PushGridsOutOfVoxels
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Remove buried grids",
        description: "Removes the dynamic grids that lie entirely inside a planet, like debris that fell through the surface and jitters near the planet's center. Static grids stay. Only in offline games and multiplayer games hosted by this client."
    )]
    public bool RemoveBuriedGrids
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Slider(
        1f,
        60f,
        1f,
        SliderAttribute.SliderType.Integer,
        label: "Buried grid sweep (min)",
        description: "Minutes between two sweeps for buried grids",
        enabledBy: nameof(RemoveBuriedGrids)
    )]
    public int BuriedGridSweepMinutes
    {
        get;
        set => SetField(ref field, value);
    } = 5;

    [Checkbox(
        label: "Calm connected ships",
        description: "Of ships joined by locked connectors, only the strongest not being flown keeps its dampeners and gyros slowing the group down, so they don't fight the pilot's ship. No ship setting changes. Only where the game is the server."
    )]
    public bool CalmConnectedShips
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix turret target groups",
        description: "Refreshes the turret target groups in linear instead of quadratic time (MyGridTargeting.RefreshGridConnections)"
    )]
    public bool FixTargetGroups
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix antenna refresh",
        description: "Refreshes a radio antenna's broadcaster and receiver sets only when something in range changed, and at least once per second (MyRadioAntenna.UpdateAfterSimulation10)"
    )]
    public bool FixAntennaRefresh
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix state sync of loading objects",
        description: "When hosting a multiplayer game: sets aside the state sync of objects a client is still loading, instead of putting it back into the queue every tick (MyReplicationServer.FilterStateSync)"
    )]
    public bool FixPendingStateSync
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Slider(
        ClusterPadding.Minimum,
        ClusterPadding.Vanilla,
        100f,
        SliderAttribute.SliderType.Integer,
        label: "Physics cluster padding",
        description: "Local padding around bodies when the game rebuilds physics clusters. A multiplayer server running Performance can override it for the session. Your saved setting stays here.",
        unit: "m"
    )]
    public int PhysicsClusterPadding
    {
        get;
        set => SetField(ref field, value);
    } = ClusterPadding.Default;

    // No UI. Missing from configs saved before 1.23.1, see ClusterPadding.Migrate.
    public bool PhysicsClusterPaddingMigrated { get; set; }

    [Separator("Requires restart")]
    [Checkbox(
        label: "Reserve space for planet terrain",
        description: "Reduce physics rebuilds in single player and games you host. Requires 500 m padding and at least 32 grids in one physics cluster. Incoming grids may join sooner. Experimental."
    )]
    public bool ReservePlanetClusterSpace
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Cache faction tag hashes",
        description: "Reuse faction tag hashes during radio relay and ownership checks."
    )]
    public bool CacheFactionTagHashes
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix physics performance (needs restart)",
        description: "Faster MyClusterTree.ReorderClusters (needs restart)"
    )]
    public bool FixPhysics
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Dropdown(
        label: "Physics thread count",
        description: "Game: leaves the sizing of the Havok worker thread pool to the game.\r\nAuto: one worker per physical CPU core, minus one to leave the main thread a core of its own, at most 6. Hyper-threading siblings are not counted, they only add contention.\r\nManual: exactly the number below. Needs a restart."
    )]
    public HavokThreadCountMode HavokThreadCountMode
    {
        get;
        set
        {
            if (SetField(ref field, value) && value == HavokThreadCountMode.Auto)
                HavokThreadCount = HavokThreads.Auto;
        }
    } = HavokThreadCountMode.Auto;

    // In the Auto mode the count is always this machine's number, whatever was stored or set
    [Slider(
        HavokThreads.Min,
        HavokThreads.Max,
        1f,
        SliderAttribute.SliderType.Integer,
        label: "Physics threads",
        description: "Number of Havok worker threads used in the Manual mode. It can only be changed in the Manual mode. In the Auto mode it shows the number this machine gets, in the Game mode it is unused. Havok caps the pool on its own (11 workers on a 16 core host), so a larger number stops making a difference. Needs a restart.",
        enabledBy: nameof(HavokThreadCountEditable)
    )]
    public int HavokThreadCount
    {
        get;
        set =>
            SetField(
                ref field,
                HavokThreadCountMode == HavokThreadCountMode.Auto ? HavokThreads.Auto : value
            );
    } = HavokThreads.Auto;

    public bool HavokThreadCountEditable => HavokThreadCountMode == HavokThreadCountMode.Manual;

    [Checkbox(
        label: "Fix character performance (needs restart)",
        description: "Disables character footprint logic on server side (needs restart)"
    )]
    public bool FixCharacter
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Separator("Optional")]
    [Checkbox(
        label: "Less frequent update of block access rights",
        description: "Caches the result of MyCubeBlock.GetUserRelationToOwner and MyTerminalBlock.HasPlayerAccessReason"
    )]
    public bool FixAccess
    {
        get;
        set => SetField(ref field, value);
    } = true;

    // Server only
    public bool FixTextPanel
    {
        get => false;
        set { }
    }

    [Checkbox(
        label: "Conveyor network performance fixes",
        description: "Caches conveyor network lookups"
    )]
    public bool FixConveyor
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Conveyor searches without locks",
        description: "Conveyor searches running on several threads at once no longer wait for each other on every conveyor endpoint they visit"
    )]
    public bool FixConveyorSearch
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Fix toolbar group updates",
        description: "Caches the terminal actions of block groups on the toolbar for a second (MyToolbarItemTerminalGroup.GetActionsWithGenericDuplicates)"
    )]
    public bool FixToolbar
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Disable functional blocks in projected grids",
        description: "Disable functional blocks in projected grids without affecting the blocks built from the projection"
    )]
    public bool FixProjection
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Separator("Programmable blocks")]
    [Checkbox(
        label: "Cache compiled scripts",
        description: "Caches compiled in-game scripts (PB programs) to reduce lag"
    )]
    public bool CacheScripts
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Skip redundant updates of PB access to blocks",
        description: "Skips MyGridTerminalSystem.UpdateGridBlocksOwnership before a programmable block run when the owner, the blocks and their ownership have not changed since the last run (faction and admin changes are picked up within 2 seconds)"
    )]
    public bool FixTerminal
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Per-thread PB instruction counter (needs restart)",
        description: "Gives every thread its own programmable block instruction counter, so scripts can run on a worker thread. Needs a restart."
    )]
    public bool FixScriptCounter
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Slider(
        0.1f,
        100f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "Per-PB soft run time limit",
        description: "A script whose own code runs longer than this in 3 runs in a row is stopped. One slow run does not stop it. Needs the per-thread PB instruction counter.",
        enabledBy: nameof(FixScriptCounter),
        unit: "ms"
    )]
    public float ScriptSoftLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 10f;

    [Slider(
        0.1f,
        1000f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "Per-PB hard run time limit",
        description: "Longest time a single programmable block run may take. The game's own limit is 3000 ms. A script over the limit is stopped in the middle of the run, like one over the instruction limit. Needs the per-thread PB instruction counter.",
        enabledBy: nameof(FixScriptCounter),
        unit: "ms"
    )]
    public float ScriptRunLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 100f;

    [Slider(
        0.1f,
        1000f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "Run time limit after loading",
        description: "Longest time each of the first 10 runs of a script the game loaded may take: after a world load or a paste, many scripts set themselves up again. Not for a recompile. The per-player limits do not count these runs, and once one of them ran over the per-PB limit in a frame, the others that can wait are held to a later frame. Off at or under the per-PB hard limit. Needs the per-thread PB instruction counter.",
        enabledBy: nameof(FixScriptCounter),
        unit: "ms"
    )]
    public float ScriptWakeRunLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 500f;

    [Dropdown(
        label: "Per-player limit mode",
        description: "Per-player programmable block time quota. Off does nothing. Report logs the PBs it would turn off. Enforce turns off a player's most expensive PBs of the frame when all their PBs together run longer than the limits below. NPCs are not limited. Needs the per-thread PB instruction counter.",
        enabledBy: nameof(FixScriptCounter)
    )]
    public ScriptPlayerQuotaMode ScriptPlayerQuota
    {
        get;
        set => SetField(ref field, value);
    } = ScriptPlayerQuotaMode.Off;

    [Slider(
        0.1f,
        100f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "Per-player soft run time limit",
        description: "PB time per player and frame that turns off the player's most expensive PB when exceeded in 3 frames in a row.",
        enabledBy: nameof(ScriptPlayerQuotaEditable),
        unit: "ms"
    )]
    public float ScriptPlayerSoftLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 10f;

    [Slider(
        0.1f,
        1000f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "Per-player hard run time limit",
        description: "PB time per player and frame that turns off the player's most expensive PBs, the longest first, until the rest fits, when exceeded once. Not checked in a frame with a full garbage collection.",
        enabledBy: nameof(ScriptPlayerQuotaEditable),
        unit: "ms"
    )]
    public float ScriptPlayerHardLimitMs
    {
        get;
        set => SetField(ref field, value);
    } = 100f;

    [Checkbox(
        label: "Per-player limit exempts admins",
        description: "Admins are not limited by the per-player PB time quota.",
        enabledBy: nameof(ScriptPlayerQuotaEditable)
    )]
    public bool ScriptPlayerQuotaExemptAdmins
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Checkbox(
        label: "PB proxies",
        description: "Hands the scripts that could run on a worker thread proxy objects instead of the game objects they use, so their game calls can be checked and their writes delayed. Applies to scripts compiled or loaded afterwards.",
        enabledBy: nameof(FixScriptCounter)
    )]
    public bool FixScriptProxies
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Checkbox(
        label: "PB frame budget",
        description: "Holds the programmable block runs of a frame to the time budget below and delays the rest to later frames, the longest waiting first. Runs from timers, buttons and other scripts are not delayed, but count against the budget. Needs the per-thread PB instruction counter.",
        enabledBy: nameof(FixScriptCounter)
    )]
    public bool FixScriptScheduler
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Slider(
        0.1f,
        100f,
        0.1f,
        SliderAttribute.SliderType.Float,
        label: "PB time per frame",
        description: "Programmable block time per frame. A run starts only if the time used so far plus the longest of its last 10 run times fits.",
        enabledBy: nameof(ScriptFrameBudgetEditable),
        unit: "ms"
    )]
    public float ScriptFrameBudgetMs
    {
        get;
        set => SetField(ref field, value);
    } = 10f;

    [Dropdown(
        label: "PB thread count",
        description: "Auto: the same number as the automatic physics thread count. Manual: exactly the number below. Used by the PB frame budget for the scripts with proxies, which then run on that many threads, the main thread included.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public ScriptThreadCountMode ScriptThreadCountMode
    {
        get;
        set => SetField(ref field, value);
    } = ScriptThreadCountMode.Auto;

    [Slider(
        ScriptThreads.Min,
        ScriptThreads.Max,
        1f,
        SliderAttribute.SliderType.Integer,
        label: "PB threads",
        description: "Number of threads running programmable block scripts in the Manual mode, the main thread included.",
        enabledBy: nameof(ScriptThreadCountEditable)
    )]
    public int ScriptThreadCount
    {
        get;
        set => SetField(ref field, value);
    } = ScriptThreads.Auto;

    [Separator("PB on worker thread")]
    [Checkbox(
        label: "LCD sprites",
        description: "Scripts drawing sprites on LCDs (DrawFrame) may run on a worker thread. The sprites are collected on the worker and sent to the LCD on the main thread after the scripts ran. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainSprites
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Block access checks",
        description: "Scripts checking access to blocks and grids (CanAccess) may run on a worker thread. The checks read ownership the main thread prepares before the scripts run. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainAccess
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Terminal properties and actions",
        description: "Scripts reading terminal properties and actions (GetProperty, GetActionWithName, GetValue, SetValue, ApplyAction) may run on a worker thread. Lookups use per-thread lists, and values set and actions applied are made on the main thread after the scripts ran. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainTerminal
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Block detailed info",
        description: "Scripts reading DetailedInfo of blocks may run on a worker thread. The game's shared number formatting buffer becomes per thread. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainDetailedInfo
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Intergrid communication",
        description: "Scripts using IGC (broadcast and unicast listeners and messages) may run on a worker thread. Listener registration and sends are serialized, messages are delivered as before. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainIgc
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Gravity of ship controllers",
        description: "Scripts reading the artificial or total gravity of ship controllers and parachutes may run on a worker thread. The gravity generators are brought up to date on the main thread before the scripts run. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainGravity
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Sensors, turrets and cameras",
        description: "Scripts reading turret, turret controller and sensor targets, camera raycasts, the nearest player of a remote control or the hacking state of blocks may run on a worker thread. Raycasts query the physics world from worker threads. Higher risk: off by default because it puts physics queries on worker threads. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainSensing
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Checkbox(
        label: "Inventory transfers",
        description: "Scripts moving items between inventories or checking conveyor connections (TransferItemTo, CanTransferItemTo, IsConnectedTo) may run on a worker thread. The moves are made on the main thread after the scripts ran. Higher risk: off by default because a script sees the old inventory contents until its next run, so a loop moving items until an inventory is empty would not end. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainTransfers
    {
        get;
        set => SetField(ref field, value);
    } = false;

    [Checkbox(
        label: "Running other PBs",
        description: "Scripts running other programmable blocks (TryRun) may run on a worker thread. The other PB runs on the same thread if its script may run on a worker thread too and it is in the same grid group; otherwise TryRun returns false, as for a busy PB. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainTryRun
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Inventory helpers",
        description: "Scripts using the inventory helper methods of terminal blocks (HasInventory, GetInventory, GetInventoryCount, Get/SetUseConveyorSystem) may run on a worker thread. Needs the PB frame budget and proxies with more than one PB thread.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptOffMainInventory
    {
        get;
        set => SetField(ref field, value);
    } = true;

    [Checkbox(
        label: "Log thread decisions",
        description: "Logs for each programmable block whether its script runs on the main thread or on a worker thread, and why: the game members that keep it on the main thread, or the PB on worker thread options it needs. Logged when a PB is first seen and when the decision changes. Off by default because it is only for diagnosing why a script stays on the main thread; it logs only on changes, so it can stay on.",
        enabledBy: nameof(ScriptThreadsUsed)
    )]
    public bool ScriptLogThreadDecisions
    {
        get;
        set => SetField(ref field, value);
    } = false;

    public bool ScriptPlayerQuotaEditable =>
        FixScriptCounter && ScriptPlayerQuota != ScriptPlayerQuotaMode.Off;

    public bool ScriptFrameBudgetEditable => FixScriptCounter && FixScriptScheduler;

    // The thread count matters only when the frame budget runs scripts with proxies
    public bool ScriptThreadsUsed => FixScriptCounter && FixScriptScheduler && FixScriptProxies;

    public bool ScriptThreadCountEditable =>
        ScriptThreadsUsed && ScriptThreadCountMode == ScriptThreadCountMode.Manual;

    #region Property change notification boilerplate

    public static readonly Config Default = new Config();
    public static readonly Config Current = ConfigStorage.Load();

    public event PropertyChangedEventHandler PropertyChanged;

    protected virtual void OnPropertyChanged(string propertyName)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetField<T>(ref T field, T value, [CallerMemberName] string propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    #endregion
}
