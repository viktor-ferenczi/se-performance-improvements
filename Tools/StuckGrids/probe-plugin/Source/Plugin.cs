using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using HarmonyLib;
using Havok;
using Sandbox;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Game.ObjectBuilders.Components;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Plugins;
using VRageMath;

namespace StuckProbe;

// Measurement probe for SE-753, on the dedicated server or an offline client. Rams a ship
// (STUCK_SHIP, with its whole physical group) into a station (STUCK_STATION) and measures the
// simulation speed.
//
// STUCK_SHOTS lists the shots to try, separated by ';', each "x,y,z,dx,dy,dz,speed[,advance]": the
// station cell aimed at, the direction of flight in the station's own axes, the speed in m/s and
// how far to move the start towards the target (the ship starts 10 m from touching the station). The first
// shot is placed STUCK_WARMUP seconds after the world is ready. A shot places the ship in front of
// the target, launches it 2 s later and watches it for 10 s. If the ship stays in deep contact
// with the station (deeper than 0.25 m for 3 seconds in a row) it is entangled: probe.log says
// ENTANGLED and no further shot is tried. The probe measures STUCK_SECONDS from the launch of the
// entangling or the last shot, then writes DONE into probe.log.
//
// Every second one line goes into STUCK_PROBE_DIR/seconds.tsv: the shot, the frames simulated in
// that second (60 = full speed), the mean MySession.Update time, the ship's distance from the
// station and its speed, and the contact points reported between ship and station that second,
// with their deepest penetration.
//
// Voxel mode (SE-770): STUCK_VOXEL=planet or asteroid spawns a Moon (19 km) or an asteroid prefab
// 60 km from the station when the world is ready. A shot then places the ship with its center
// STUCK_DEPTH meters below the voxel's surface, on the side facing the station, inside a new
// no-damage safe zone when STUCK_SAFEZONE=1. STUCK_UNPOWERED=1 turns off the functional blocks of
// the ship's grids after the placement, so it falls like debris (SE-779). STUCK_HOLE=<meters> cuts
// a sphere of that radius out of the voxel around the placement, like a mined cavern, and
// STUCK_SPIN=1 sets the ship turning every second, so its physics never sleeps. STUCK_STATIC=1
// converts the placed ship to a static grid. The distance column is the ship's distance from
// where it was placed, the contact columns count ship-voxel contacts.
//
// Debris mode (SE-937): with STUCK_VOXEL=planet, STUCK_DEBRIS lists large grid blocks as
// "TypeId/SubtypeId", separated by ','. The shot drops STUCK_DEBRIS_COPIES single-block grids of
// each, unpowered and turned at random, from 3 m above the Moon's surface, 30 m apart, instead
// of placing and launching the ship. STUCK_WAKE=1 wakes them every second, so they never sleep,
// like the debris seen on a live server. Once the window ends, probe.log gets one DEBRIS line per grid: the height
// of its center above the surface at the end, the lowest and highest it was over the last
// half of the window, and how far it moved in that half.
//
// Rover mode (issue #162): with STUCK_VOXEL=planet, STUCK_ROVER names a rover prefab, like
// RespawnRover. The shot builds a static large grid platform of STUCK_PLATFORM_BLOCK
// (LargeBlockArmorBlock), STUCK_PLATFORM blocks square and one thick, 20 m above the surface of
// STUCK_PLANET (Moon, 0.25 g; Triton has 1 g), on the side STUCK_PLATFORM_UP=x,y,z points to
// (the station's side), and drops the rover upright from STUCK_DROP meters above it.
// STUCK_PLATFORM_UP=0,-1,0 reproduces the issue: the old code read the contact normal's Y as
// the depth. STUCK_ROLL=<m/s> keeps the rover rolling forward. STUCK_INTRUDER=1 also places a
// small grid cube of 3x3x3 armor blocks 10 m from the rover, its bottom STUCK_INTRUDER_DEPTH
// (0.5) meters deep in the platform, to check that a small grid really stuck is pushed out.
// The distance column is how far the rover moved sideways since it was dropped, the contact
// columns count rover-platform contacts. probe.log gets the heights of the rover and its wheels
// for 15 seconds after the drop, and once the window ends a ROVER line: the largest and last
// sideways move, and the updates in which the rover moved more than 0.2 m further than its
// velocity explains (teleports). Then one line per rover grid, an INTRUDER line, and NORMALS:
// the deep rover-platform contacts by the direction of their normal, and the lowest value
// HkContactPoint.Distance gave for a wheel.
//
// Heads mode (SE-3459): see Heads.cs.
public class Plugin : IPlugin
{
    public void Init(object gameInstance)
    {
        new Harmony("StuckProbe").PatchAll(typeof(Plugin).Assembly);
        Probe.Log("loaded");
    }

    public void Update() { }

    public void Dispose() { }
}

public static class Probe
{
    // HkContactPoint.Distance reads the Y component of the normal (its field offset is wrong in
    // HavokWrapper), the distance is the W of NormalAndDistance, which the game itself reads
    private static float TrueDepth(ref HkContactPointEvent value) =>
        value.ContactPoint.NormalAndDistance.W;

    private const double LaunchDelay = 2;
    private const double Watch = 10;
    private const float EntangledDepth = -0.25f;
    private const int EntangledSeconds = 3;

    private static readonly string Dir =
        Environment.GetEnvironmentVariable("STUCK_PROBE_DIR") ?? ".";
    private static readonly long ShipId = long.Parse(
        Environment.GetEnvironmentVariable("STUCK_SHIP") ?? "0"
    );
    private static readonly long StationId = long.Parse(
        Environment.GetEnvironmentVariable("STUCK_STATION") ?? "0"
    );
    private static readonly double Warmup = Number("STUCK_WARMUP", 20);
    private static readonly string VoxelKind = Environment.GetEnvironmentVariable("STUCK_VOXEL");
    private static readonly double Depth = Number("STUCK_DEPTH", 0);
    private static readonly bool SafeZone =
        Environment.GetEnvironmentVariable("STUCK_SAFEZONE") == "1";
    private static readonly bool Unpowered =
        Environment.GetEnvironmentVariable("STUCK_UNPOWERED") == "1";
    private static readonly double Hole = Number("STUCK_HOLE", 0);
    private static readonly bool Spin = Environment.GetEnvironmentVariable("STUCK_SPIN") == "1";
    private static readonly bool Static = Environment.GetEnvironmentVariable("STUCK_STATIC") == "1";
    private static readonly string[] Debris = (
        Environment.GetEnvironmentVariable("STUCK_DEBRIS") ?? ""
    ).Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
    private static readonly int DebrisCopies = (int)Number("STUCK_DEBRIS_COPIES", 3);
    private static readonly bool Wake = Environment.GetEnvironmentVariable("STUCK_WAKE") == "1";
    private static readonly List<DebrisGrid> DebrisGrids = new List<DebrisGrid>();
    private static readonly int HeadCount = (int)Number("STUCK_HEADS", 0);
    private static MyVoxelBase voxel;
    private static readonly string Rover = Environment.GetEnvironmentVariable("STUCK_ROVER");
    private static readonly string Planet =
        Environment.GetEnvironmentVariable("STUCK_PLANET") ?? "Moon";
    private static readonly int PlatformSize = (int)Number("STUCK_PLATFORM", 16);
    private static readonly double Drop = Number("STUCK_DROP", 1);
    private static readonly bool Intruder =
        Environment.GetEnvironmentVariable("STUCK_INTRUDER") == "1";
    private static readonly double IntruderDepth = Number("STUCK_INTRUDER_DEPTH", 0.5);
    private static readonly List<MyCubeGrid> RoverGrids = new List<MyCubeGrid>();
    private static MyCubeGrid platform;
    private static MyCubeGrid rover;
    private static volatile bool spawned;
    private static int tiltLogs;
    private static readonly double Roll = Number("STUCK_ROLL", 0);
    private static Vector3D? lastCenter;
    private static double maxJump;
    private static int jumps;
    private static readonly string PlatformBlock =
        Environment.GetEnvironmentVariable("STUCK_PLATFORM_BLOCK") ?? "LargeBlockArmorBlock";
    private static MyCubeGrid intruder;
    private static Vector3D up;
    private static Vector3D platformTop;
    private static Vector3D roverFrom;
    private static Vector3D intruderFrom;
    private static double roverMax;
    private static int normalsUp;
    private static int normalsDown;
    private static int wheelDeep;
    private static float wheelDeepest;
    private static float wheelNormalY;
    private static Vector3D placedCenter;
    private static readonly double Seconds = Number("STUCK_SECONDS", 180);
    private static readonly double[][] Shots = (
        Environment.GetEnvironmentVariable("STUCK_SHOTS") ?? "0,14,0,0,-1,0,200"
    )
        .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(s =>
            s.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray()
        )
        .ToArray();

    private static readonly Stopwatch Clock = new Stopwatch();
    private static int shot = -1;
    private static double placedAt;
    private static double launchedAt = -1;
    private static bool entangled;
    private static int deepSeconds;
    private static double windowStart;
    private static int frames;
    private static long updateTicks;
    private static bool done;
    private static StreamWriter table;

    private static readonly object ContactLock = new object();
    private static int contacts;
    private static int deep;
    private static float deepest;

    private static double Number(string name, double fallback) =>
        double.TryParse(
            Environment.GetEnvironmentVariable(name),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out var value
        )
            ? value
            : fallback;

    public static void Log(string message)
    {
        Directory.CreateDirectory(Dir);
        File.AppendAllText(
            Path.Combine(Dir, "probe.log"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} {message}\n"
        );
    }

    public static void EndFrame(long ticks)
    {
        if (done)
            return;

        if (!Clock.IsRunning)
        {
            Clock.Start();
            Log(
                $"world ready, {Shots.Length} shots, the first in {Warmup} s, measuring {Seconds} s after the last launch"
            );
            table = new StreamWriter(Path.Combine(Dir, "seconds.tsv"));
            if (VoxelKind != null && HeadCount == 0)
                SpawnVoxel();
            table.WriteLine(
                "shot\tsecond\tframes\tupdate_ms\tphysics_ratio\tdistance_m\tspeed_mps\tcontacts\tdeep\tdeepest_m\tactive"
            );
        }

        // The world has no player, and the respawn screen pauses an offline game
        if (MySandboxGame.IsPaused)
            MySandboxGame.IsPaused = false;

        if (HeadCount != 0)
        {
            done = Heads.Update(HeadCount, VoxelKind == "asteroid", Warmup, Seconds);
            if (done)
                Log("DONE");
            return;
        }

        frames++;
        updateTicks += ticks;
        var now = Clock.Elapsed.TotalSeconds;

        if (shot < 0 && now >= Warmup)
            Place(0, now);

        if (shot >= 0 && launchedAt < placedAt && now >= placedAt + LaunchDelay)
            Launch(now);

        if (rover != null && !rover.Closed)
            WatchJumps();

        if (now - windowStart < 1)
            return;

        int c,
            d;
        float dd;
        lock (ContactLock)
        {
            c = contacts;
            d = deep;
            dd = deepest;
            contacts = deep = 0;
            deepest = 0;
        }

        MyEntities.TryGetEntityById(ShipId, out MyCubeGrid ship);
        MyEntities.TryGetEntityById(StationId, out MyCubeGrid station);
        if (Rover != null)
            ship = TrackRover();
        var distance =
            Rover != null ? (ship != null ? Sideways(ship, roverFrom) : -1)
            : VoxelKind != null && ship != null
                ? Vector3D.Distance(ship.PositionComp.WorldAABB.Center, placedCenter)
            : ship != null && station != null
                ? Vector3D.Distance(
                    ship.PositionComp.WorldAABB.Center,
                    station.PositionComp.WorldAABB.Center
                )
            : -1;
        var speed = ship?.Physics?.LinearVelocity.Length() ?? -1;
        var active =
            ship?.Physics == null ? -1
            : ship.Physics.IsActive ? 1
            : 0;
        if (Spin && ship?.Physics != null && launchedAt >= placedAt && shot >= 0)
            ship.Physics.AngularVelocity = Vector3.Up;
        var launched = shot >= 0 && launchedAt >= placedAt;
        table.WriteLine(
            string.Join(
                "\t",
                shot,
                (launched ? now - launchedAt : now - Warmup).ToString(
                    "F1",
                    CultureInfo.InvariantCulture
                ),
                frames,
                (updateTicks * 1000.0 / Stopwatch.Frequency / frames).ToString(
                    "F2",
                    CultureInfo.InvariantCulture
                ),
                MyPhysics.SimulationRatio.ToString("F2", CultureInfo.InvariantCulture),
                distance.ToString("F1", CultureInfo.InvariantCulture),
                speed.ToString("F1", CultureInfo.InvariantCulture),
                c,
                d,
                dd.ToString("F3", CultureInfo.InvariantCulture),
                active
            )
        );
        table.Flush();
        windowStart = now;
        frames = 0;
        updateTicks = 0;

        if (!launched)
            return;

        deepSeconds = dd < EntangledDepth ? deepSeconds + 1 : 0;
        if (!entangled && deepSeconds >= EntangledSeconds)
        {
            entangled = true;
            Log(
                $"ENTANGLED shot {shot} ({string.Join(",", Shots[shot].Select(v => v.ToString(CultureInfo.InvariantCulture)))})"
            );
        }

        var last = entangled || shot == Shots.Length - 1;
        if (!last && now - launchedAt >= Watch)
        {
            Place(shot + 1, now);
            return;
        }

        if (DebrisGrids.Count != 0)
            TrackDebris(now - launchedAt >= Seconds / 2);

        if (last && now - launchedAt >= Seconds)
        {
            ReportDebris();
            ReportRover();
            done = true;
            table.Dispose();
            Log("DONE");
        }
    }

    private static void Place(int index, double now)
    {
        shot = index;
        placedAt = now;
        deepSeconds = 0;
        if (
            !MyEntities.TryGetEntityById(ShipId, out MyCubeGrid ship)
            || !MyEntities.TryGetEntityById(StationId, out MyCubeGrid station)
        )
        {
            Log("ship or station not found");
            return;
        }

        if (VoxelKind != null && Rover != null)
        {
            BuildPlatform(station);
            return;
        }

        if (VoxelKind != null && Debris.Length != 0)
        {
            DropDebris(station);
            return;
        }

        if (VoxelKind != null)
        {
            PlaceInVoxel(ship, station);
            return;
        }

        var s = Shots[index];
        var matrix = station.WorldMatrix;
        var target = Vector3D.Transform(new Vector3D(s[0], s[1], s[2]) * station.GridSize, matrix);
        var direction = Vector3D.Normalize(
            Vector3D.TransformNormal(new Vector3D(s[3], s[4], s[5]), matrix)
        );

        Stop(ship);
        var offset = ship.PositionComp.WorldAABB.Center - ship.PositionComp.GetPosition();
        // The optional 8th value moves the start that many meters further, into the station when
        // it is more than the 10 m gap
        var advance = s.Length > 7 ? s[7] : 0;
        var center = target - direction * (ship.PositionComp.WorldVolume.Radius + 10 - advance);
        var world = ship.WorldMatrix;
        world.Translation = center - offset;
        ship.Teleport(world);
        Stop(ship);
        Log($"shot {index}: placed {Vector3D.Distance(center, target):F0} m from the target");
    }

    private static void Launch(double now)
    {
        launchedAt = now;
        // The debris and the rover fall on their own
        if (Debris.Length != 0 || Rover != null)
            return;

        if (
            !MyEntities.TryGetEntityById(ShipId, out MyCubeGrid ship)
            || !MyEntities.TryGetEntityById(StationId, out MyCubeGrid station)
        )
            return;

        var s = Shots[shot];
        var speed = (float)s[6];
        var direction = (Vector3)
            Vector3D.Normalize(
                Vector3D.TransformNormal(new Vector3D(s[3], s[4], s[5]), station.WorldMatrix)
            );

        // Lifts the vanilla 100 m/s cap, the Octahedron server runs with a higher one
        MySector.EnvironmentDefinition.LargeShipMaxSpeed = Math.Max(
            MySector.EnvironmentDefinition.LargeShipMaxSpeed,
            speed + 10
        );
        MySector.EnvironmentDefinition.SmallShipMaxSpeed = Math.Max(
            MySector.EnvironmentDefinition.SmallShipMaxSpeed,
            speed + 10
        );

        var grids = MyCubeGridGroups
            .Static.Physical.GetGroup(ship)
            .Nodes.Select(n => n.NodeData)
            .ToList();
        foreach (var grid in grids)
        {
            if (grid.Physics == null)
                continue;

            // Havok's own cap comes from the limit when the body was made
            ((MyGridPhysics)grid.Physics).SetDefaultRigidBodyMaxVelocities();
            grid.Physics.LinearVelocity = direction * speed;
            grid.Physics.AngularVelocity = Vector3.Zero;
        }

        Log($"shot {shot}: launched {grids.Count} grids at {speed} m/s");
    }

    internal static void Stop(MyCubeGrid ship)
    {
        foreach (var node in MyCubeGridGroups.Static.Physical.GetGroup(ship).Nodes)
        {
            if (node.NodeData.Physics == null)
                continue;

            node.NodeData.Physics.LinearVelocity = Vector3.Zero;
            node.NodeData.Physics.AngularVelocity = Vector3.Zero;
        }
    }

    private static void SpawnVoxel()
    {
        var at =
            MyEntities.GetEntityById(StationId).PositionComp.GetPosition()
            + new Vector3D(0, 0, 60000);
        voxel =
            VoxelKind == "planet"
                ? (MyVoxelBase)MyAPIGateway.Session.VoxelMaps.SpawnPlanet(Planet, 19000, 770, at)
                : (MyVoxelBase)
                    MyAPIGateway.Session.VoxelMaps.CreateVoxelMapFromStorageName(
                        "SE770Asteroid",
                        "Asteroid256-001",
                        at
                    );
        Log($"spawned {VoxelKind} {voxel?.EntityId} at {voxel?.PositionComp.WorldAABB.Center}");
    }

    private static void PlaceInVoxel(MyCubeGrid ship, MyCubeGrid station)
    {
        var center = voxel.PositionComp.WorldAABB.Center;
        var up = Vector3D.Normalize(station.PositionComp.GetPosition() - center);
        Vector3D surface;
        if (voxel is MyPlanet planet)
            surface = planet.GetClosestSurfacePointGlobal(center + up * 100000);
        else
        {
            var line = new LineD(center + up * 1000, center);
            if (!voxel.GetIntersectionWithLine(ref line, out Vector3D? hit) || !hit.HasValue)
            {
                Log("no asteroid surface found");
                return;
            }
            surface = hit.Value;
        }

        placedCenter = surface - up * Depth;
        if (Hole > 0)
        {
            var sphere = MyAPIGateway.Session.VoxelMaps.GetSphereVoxelHand();
            sphere.Center = placedCenter;
            sphere.Radius = (float)Hole;
            MyAPIGateway.Session.VoxelMaps.CutOutShape(voxel, sphere);
            Log($"cut a {Hole} m hole");
        }
        Stop(ship);
        var offset = ship.PositionComp.WorldAABB.Center - ship.PositionComp.GetPosition();
        var world = ship.WorldMatrix;
        world.Translation = placedCenter - offset;
        ship.Teleport(world);
        Stop(ship);

        if (Static)
            ship.ConvertToStatic();

        // Debris has no power: no dampeners hold it against the gravity
        if (Unpowered)
        {
            foreach (var node in MyCubeGridGroups.Static.Physical.GetGroup(ship).Nodes)
            {
                foreach (var block in node.NodeData.GetFatBlocks().OfType<MyFunctionalBlock>())
                    block.Enabled = false;
            }
        }

        if (SafeZone)
        {
            var zone = new MyObjectBuilder_SafeZone
            {
                PositionAndOrientation = new MyPositionAndOrientation(
                    MatrixD.CreateTranslation(surface)
                ),
                Radius = 500,
                PersistentFlags = MyPersistentEntityFlags2.InScene,
                Shape = MySafeZoneShape.Sphere,
                AccessTypePlayers = MySafeZoneAccess.Blacklist,
                AccessTypeFactions = MySafeZoneAccess.Blacklist,
                AccessTypeGrids = MySafeZoneAccess.Blacklist,
                AccessTypeFloatingObjects = MySafeZoneAccess.Blacklist,
                AllowedActions = MySafeZoneAction.All & ~MySafeZoneAction.Damage,
                Enabled = true,
                IsVisible = true,
            };
            MyEntities.CreateFromObjectBuilderAndAdd(zone, false);
        }

        Log(
            $"shot {shot}: placed the ship {Depth} m into the {VoxelKind}, safe zone {SafeZone}, unpowered {Unpowered}, spin {Spin}, static {ship.IsStatic}"
        );
    }

    private sealed class DebrisGrid
    {
        public string Name;
        public long EntityId;
        public double Low = double.MaxValue;
        public double High = double.MinValue;
        public double Last;
        public Vector3D? From;
        public Vector3D At;
    }

    private static void DropDebris(MyCubeGrid station)
    {
        var planet = (MyPlanet)voxel;
        var center = planet.PositionComp.WorldAABB.Center;
        var up = Vector3D.Normalize(station.PositionComp.GetPosition() - center);
        var right = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
        var forward = Vector3D.Cross(up, right);
        var random = new Random(937);
        var index = 0;
        foreach (var item in Debris)
        {
            var id = MyDefinitionId.Parse("MyObjectBuilder_" + item);
            for (var copy = 0; copy < DebrisCopies; copy++, index++)
            {
                var above =
                    center + up * 30000 + right * (30 * (index % 6)) + forward * (30 * (index / 6));
                var surface = planet.GetClosestSurfacePointGlobal(above);
                var turn = Quaternion.Normalize(
                    new Quaternion(
                        (float)random.NextDouble() - 0.5f,
                        (float)random.NextDouble() - 0.5f,
                        (float)random.NextDouble() - 0.5f,
                        (float)random.NextDouble() - 0.5f
                    )
                );
                var matrix = MatrixD.CreateFromQuaternion(turn);
                matrix.Translation = surface + Vector3D.Normalize(surface - center) * 3;

                var block = (MyObjectBuilder_CubeBlock)
                    MyObjectBuilderSerializer.CreateNewObject(id.TypeId, id.SubtypeName);
                block.Min = Vector3I.Zero;
                block.IntegrityPercent = 1;
                block.BuildPercent = 1;
                if (block is MyObjectBuilder_FunctionalBlock functional)
                    functional.Enabled = false;

                var grid = new MyObjectBuilder_CubeGrid
                {
                    GridSizeEnum = MyCubeSize.Large,
                    IsStatic = false,
                    PersistentFlags =
                        MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
                    PositionAndOrientation = new MyPositionAndOrientation(matrix),
                    CreatePhysics = true,
                    DisplayName = $"Debris {id.SubtypeName} {copy}",
                };
                grid.CubeBlocks.Add(block);
                MyEntities.RemapObjectBuilder(grid);
                var entity = MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
                DebrisGrids.Add(
                    new DebrisGrid { Name = id.SubtypeName, EntityId = entity?.EntityId ?? 0 }
                );
            }
        }

        Log($"shot {shot}: dropped {DebrisGrids.Count} debris grids onto the {VoxelKind}");
    }

    // Height of the grid's center above the surface, measured from the planet's center
    private static double Height(MyCubeGrid grid)
    {
        var planet = (MyPlanet)voxel;
        var position = grid.PositionComp.WorldAABB.Center;
        var center = planet.PositionComp.WorldAABB.Center;
        var surface = planet.GetClosestSurfacePointGlobal(position);
        return Vector3D.Distance(position, center) - Vector3D.Distance(surface, center);
    }

    private static void TrackDebris(bool settled)
    {
        foreach (var debris in DebrisGrids)
        {
            if (!MyEntities.TryGetEntityById(debris.EntityId, out MyCubeGrid grid))
                continue;

            if (Wake)
                grid.Physics?.ForceActivate();

            debris.Last = Height(grid);
            debris.At = grid.PositionComp.WorldAABB.Center;
            if (!settled)
                continue;

            debris.From ??= debris.At;
            debris.Low = Math.Min(debris.Low, debris.Last);
            debris.High = Math.Max(debris.High, debris.Last);
        }
    }

    private static void ReportDebris()
    {
        foreach (var debris in DebrisGrids)
        {
            var gone = !MyEntities.TryGetEntityById(debris.EntityId, out MyCubeGrid _);
            var moved = debris.From.HasValue ? Vector3D.Distance(debris.From.Value, debris.At) : -1;
            Log(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "DEBRIS {0} {1}: height {2:F2} m, last half {3:F2} to {4:F2} m, moved {5:F2} m{6}",
                    debris.Name,
                    debris.EntityId,
                    debris.Last,
                    debris.Low,
                    debris.High,
                    moved,
                    gone ? ", GONE" : ""
                )
            );
        }
    }

    private static MyCubeGrid AddGrid(
        string name,
        MyCubeSize size,
        bool isStatic,
        MatrixD matrix,
        IEnumerable<Vector3I> cells,
        string subtype
    )
    {
        var grid = new MyObjectBuilder_CubeGrid
        {
            GridSizeEnum = size,
            IsStatic = isStatic,
            PersistentFlags = MyPersistentEntityFlags2.InScene | MyPersistentEntityFlags2.Enabled,
            PositionAndOrientation = new MyPositionAndOrientation(matrix),
            CreatePhysics = true,
            DisplayName = name,
        };
        foreach (var cell in cells)
        {
            grid.CubeBlocks.Add(
                new MyObjectBuilder_CubeBlock
                {
                    SubtypeName = subtype,
                    Min = cell,
                    IntegrityPercent = 1,
                    BuildPercent = 1,
                }
            );
        }
        MyEntities.RemapObjectBuilder(grid);
        return (MyCubeGrid)MyEntities.CreateFromObjectBuilderAndAdd(grid, false);
    }

    private static IEnumerable<Vector3I> Box(int x, int y, int z)
    {
        for (var i = 0; i < x; i++)
        for (var j = 0; j < y; j++)
        for (var k = 0; k < z; k++)
            yield return new Vector3I(i, j, k);
    }

    // A matrix with the grid's local up along the planet's up, its first cell at the corner
    private static MatrixD Corner(Vector3D center, Vector3D size, double gridSize)
    {
        var right = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
        var backward = Vector3D.Cross(right, up);
        var matrix = MatrixD.CreateWorld(Vector3D.Zero, -backward, up);
        matrix.Translation =
            center
            - (right * (size.X - 1) + up * (size.Y - 1) + backward * (size.Z - 1)) * gridSize / 2;
        return matrix;
    }

    private static void BuildPlatform(MyCubeGrid station)
    {
        var planet = (MyPlanet)voxel;
        var center = planet.PositionComp.WorldAABB.Center;
        up = Vector3D.Normalize(station.PositionComp.GetPosition() - center);
        var given = Environment.GetEnvironmentVariable("STUCK_PLATFORM_UP");
        if (given != null)
        {
            var v = given
                .Split(',')
                .Select(x => double.Parse(x, CultureInfo.InvariantCulture))
                .ToArray();
            up = Vector3D.Normalize(new Vector3D(v[0], v[1], v[2]));
        }
        var surface = planet.GetClosestSurfacePointGlobal(center + up * 30000);
        var middle = surface + up * 20;
        platformTop = middle + up * 1.25;
        platform = AddGrid(
            "Platform",
            MyCubeSize.Large,
            true,
            Corner(middle, new Vector3D(PlatformSize, 1, PlatformSize), 2.5),
            Box(PlatformSize, 1, PlatformSize),
            PlatformBlock
        );

        var forward = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
        MyPrefabManager.Static.SpawnPrefab(
            RoverGrids,
            Rover,
            platformTop + up * 10,
            forward,
            up,
            // Like the respawn rovers: the prefab's own orientation is not upright
            spawningOptions: SpawningOptions.RotateFirstCockpitTowardsDirection,
            callbacks: new Stack<Action>(new Action[] { () => spawned = true })
        );

        if (Intruder)
        {
            // 1.5 m cube, its bottom IntruderDepth deep in the platform, 10 m to the side of the rover
            var side = Vector3D.Cross(forward, up);
            intruder = AddGrid(
                "Intruder",
                MyCubeSize.Small,
                false,
                Corner(
                    platformTop + up * (0.75 - IntruderDepth) + side * 10,
                    new Vector3D(3, 3, 3),
                    0.5
                ),
                Box(3, 3, 3),
                "SmallBlockArmorBlock"
            );
            intruderFrom = intruder.PositionComp.WorldAABB.Center;
        }

        Log(
            $"shot {shot}: built a {PlatformSize}x{PlatformSize} platform {platform?.EntityId}, spawning {Rover}, intruder {intruder?.EntityId}"
        );
    }

    // Puts the spawned rover Drop meters above the platform, then returns its main grid
    private static MyCubeGrid TrackRover()
    {
        if (rover == null)
        {
            // Teleporting the rover before the prefab manager is done with it crashes the server
            if (!spawned || RoverGrids.Count == 0 || RoverGrids.Any(g => g.Physics == null))
                return null;

            var main = RoverGrids.OrderByDescending(g => g.BlocksCount).First();
            rover = main;
            var lowest = double.MaxValue;
            foreach (var grid in RoverGrids)
            {
                var corners = grid.PositionComp.WorldAABB.GetCorners();
                foreach (var corner in corners)
                    lowest = Math.Min(lowest, Vector3D.Dot(corner - platformTop, up));
            }
            var matrix = rover.WorldMatrix;
            matrix.Translation += up * (Drop - lowest);
            rover.Teleport(matrix);
            Stop(rover);
            roverFrom = rover.PositionComp.WorldAABB.Center;
            Log(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "rover lowest point was {0:F2} m above the platform, its center now {1:F2} m",
                    lowest,
                    Height(rover, platformTop)
                )
            );
            Log(
                $"rover {RoverGrids.Count} grids, main {rover.DisplayName} {rover.EntityId}, wheels {string.Join(" ", RoverGrids.Where(g => g != rover && g.BlocksCount == 1).Select(g => g.EntityId))}, dropped from {Drop} m"
            );
        }

        if (Wake)
        {
            foreach (var grid in RoverGrids)
                grid.Physics?.ForceActivate();
        }

        if (!rover.Closed)
            roverMax = Math.Max(roverMax, Sideways(rover, roverFrom));
        if (!rover.Closed && tiltLogs < 15)
        {
            tiltLogs++;
            var wheels = RoverGrids.Where(g => g != rover && !g.Closed).ToList();
            Log(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "tilt: center {0:F2} m, wheels {1} m above the platform",
                    Height(rover, platformTop),
                    string.Join(
                        " ",
                        wheels.Select(g =>
                            Height(g, platformTop).ToString("F2", CultureInfo.InvariantCulture)
                        )
                    )
                )
            );
        }
        return rover.Closed ? null : rover;
    }

    // A teleport moves the rover further in one update than its velocity does
    private static void WatchJumps()
    {
        var center = rover.PositionComp.WorldAABB.Center;
        if (lastCenter.HasValue)
        {
            var velocity = (Vector3D)rover.Physics.LinearVelocity;
            var jump = (center - lastCenter.Value - velocity / 60).Length();
            maxJump = Math.Max(maxJump, jump);
            if (jump > 0.2)
                jumps++;
        }
        lastCenter = center;

        // Rolling wheels make new contact points on every update, resting ones only now and then
        if (Roll > 0)
        {
            var forward = Vector3D.Normalize(Vector3D.CalculatePerpendicularVector(up));
            foreach (var grid in RoverGrids)
            {
                if (grid.Physics == null)
                    continue;

                var v = (Vector3D)grid.Physics.LinearVelocity;
                grid.Physics.LinearVelocity = v + forward * (Roll - Vector3D.Dot(v, forward));
            }
        }
    }

    private static double Sideways(MyCubeGrid grid, Vector3D from)
    {
        var move = grid.PositionComp.WorldAABB.Center - from;
        return (move - up * Vector3D.Dot(move, up)).Length();
    }

    private static double Height(MyCubeGrid grid, Vector3D from) =>
        Vector3D.Dot(grid.PositionComp.WorldAABB.Center - from, up);

    private static void ReportRover()
    {
        if (Rover == null)
            return;

        if (rover != null)
            Log(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "ROVER moved sideways max {0:F2} m, last {1:F2} m, its center {2:F2} m above the platform; jumps over 0.2 m in one update: {3}, largest {4:F2} m",
                    roverMax,
                    Sideways(rover, roverFrom),
                    Height(rover, platformTop),
                    jumps,
                    maxJump
                )
            );
        foreach (var grid in RoverGrids)
            Log(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "ROVER grid {0} ({1} blocks): lowest point {2:F2} m above the platform, center {3:F2} m",
                    grid.EntityId,
                    grid.BlocksCount,
                    grid.PositionComp.WorldAABB.GetCorners()
                        .Min(c => Vector3D.Dot(c - platformTop, up)),
                    Height(grid, platformTop)
                )
            );
        if (intruder != null)
            Log(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "INTRUDER moved up {0:F2} m, sideways {1:F2} m{2}",
                    Height(intruder, intruderFrom),
                    Sideways(intruder, intruderFrom),
                    intruder.Closed ? ", GONE" : ""
                )
            );
        Log(
            $"NORMALS deep rover contacts with the normal pointing towards body 0: {normalsUp}, towards body 1: {normalsDown}; on wheel grids {wheelDeep}, deepest {wheelDeepest:F3} m, lowest HkContactPoint.Distance {wheelNormalY:F3}"
        );
    }

    private static void RoverContact(ref HkContactPointEvent value)
    {
        var a = value.GetPhysicsBody(0)?.Entity as MyCubeGrid;
        var b = value.GetPhysicsBody(1)?.Entity as MyCubeGrid;
        if (a == null || b == null || platform == null || (a == platform) == (b == platform))
            return;

        var distance = TrueDepth(ref value);
        if (a == intruder || b == intruder)
            return;

        // The rover is on top of the platform: a normal pointing up points away from the platform
        var pointsUp = Vector3D.Dot(value.ContactPoint.Normal, up) > 0;
        var towardsBody0 = a == platform ? !pointsUp : pointsUp;
        lock (ContactLock)
        {
            contacts++;
            if (distance < -0.1f)
            {
                deep++;
                if (towardsBody0)
                    normalsUp++;
                else
                    normalsDown++;
            }
            if ((a == platform ? b : a).BlocksCount == 1 && distance < -0.1f)
            {
                wheelDeep++;
                wheelDeepest = Math.Min(wheelDeepest, distance);
                wheelNormalY = Math.Min(wheelNormalY, value.ContactPoint.Distance);
            }
            if (distance < deepest)
                deepest = distance;
        }
    }

    public static void Contact(ref HkContactPointEvent value)
    {
        if (Rover != null)
        {
            RoverContact(ref value);
            return;
        }

        if (VoxelKind != null)
        {
            var e0 = value.GetPhysicsBody(0)?.Entity;
            var e1 = value.GetPhysicsBody(1)?.Entity;
            if (!(e0 is MyVoxelBase && e1 is MyCubeGrid || e1 is MyVoxelBase && e0 is MyCubeGrid))
                return;
            lock (ContactLock)
            {
                contacts++;
                if (TrueDepth(ref value) < -0.1f)
                    deep++;
                if (TrueDepth(ref value) < deepest)
                    deepest = TrueDepth(ref value);
            }
            return;
        }

        var a = value.GetPhysicsBody(0)?.Entity as MyCubeGrid;
        var b = value.GetPhysicsBody(1)?.Entity as MyCubeGrid;
        if (a == null || b == null || (a.EntityId == StationId) == (b.EntityId == StationId))
            return;

        var distance = TrueDepth(ref value);
        lock (ContactLock)
        {
            contacts++;
            if (distance < -0.1f)
                deep++;
            if (distance < deepest)
                deepest = distance;
        }
    }
}

[HarmonyPatch(typeof(MySession), nameof(MySession.Update))]
public static class SessionUpdatePatch
{
    public static void Prefix(out long __state) => __state = Stopwatch.GetTimestamp();

    public static void Postfix(long __state) => Probe.EndFrame(Stopwatch.GetTimestamp() - __state);
}

[HarmonyPatch(typeof(MyGridPhysics), "RigidBody_ContactPointCallbackImpl")]
public static class ContactPatch
{
    public static void Prefix(ref HkContactPointEvent value) => Probe.Contact(ref value);
}
