using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using Content.IntegrationTests.Pair;
using Content.Server._NF.Salvage.Expeditions;
using Content.Server._NF.Salvage.Expeditions.Structure;
using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Parallax;
using Content.Server.Procedural;
using Content.Server.Salvage;
using Content.Server.Salvage.Expeditions;
using Content.Server.Shuttles.Components;
using Content.Server.Shuttles.Systems;
using Content.Server.Station.Systems;
using Content.Shared.Atmos.Components;
using Content.Shared.Construction.EntitySystems;
using Content.Shared.Decals;
using Content.Shared.Doors.Components;
using Content.Shared.EntityTable;
using Content.Shared.EntityTable.EntitySelectors;
using Content.Shared.Gravity;
using Content.Shared.Parallax.Biomes;
using Content.Shared.Physics;
using Content.Shared.Procedural;
using Content.Shared.Procedural.Furnish;
using Content.Shared.Salvage;
using Content.Shared.Salvage.Expeditions;
using Content.Shared.Salvage.Expeditions.Modifiers;
using Content.Shared.Station.Components;
using Content.Shared.Tag;
using Robust.Server.GameObjects;
using Robust.Shared.CPUJob.JobQueues.Queues;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// Generates the procedural derelict space stations (BspRoomDunGen corridor mode + RoomFurnishDunGen + DecayDunGen) and
/// the open-space salvage expedition in a real server and checks what the generator only promised on paper:
/// every referenced prototype exists, generation logs no errors, rooms stay reachable, doors and lights are placed
/// sensibly, the space map has no planet atmosphere/gravity and the mission targets end up on the station.
/// </summary>
[TestFixture]
[TestOf(typeof(DungeonSystem))]
public sealed class DerelictStationTests
{
    private static readonly string[] DerelictConfigs =
    {
        "HorizonDerelictResearch",
        "HorizonDerelictMilitary",
        "HorizonDerelictIndustrial",
        "HorizonDerelictHabitat",
        "HorizonDerelictWreck",
    };

    private static readonly int[] Seeds = { 1, 7, 42 };

    private static readonly ProtoId<TagPrototype> WallTag = "Wall";

    // The same station as the derelict ones but without the decay pass, every shape allowed, so layout, doors and
    // lights can be checked before anything is blown away.
    [TestPrototypes]
    private const string Prototypes = @"
- type: dungeonConfig
  id: HorizonTestStationIntact
  layers:
  - !type:BspRoomDunGen
    size: 64,64
    minRoom: 7,7
    maxRoom: 14,12
    splitChance: 0.2
    corridorWidth: 3
    minRooms: 6
    shapes:
    - Rectangle
    - Cross
    - Ring
    - Torus
    - H
    - L
    - T
    - U
    - Diamond
    - Circle
    - Spine
    tile: FloorSteel
  - !type:DungeonEntranceDunGen
    count: 2
    tile: FloorSteel
    contents: NFBaseAirlock
  - !type:RoomEntranceDunGen
    tile: FloorSteel
    contents: NFBaseAirlock
  - !type:EntranceFlankDunGen
    tile: FloorSteel
    contents: NFBaseWindow
  - !type:ExternalWindowDunGen
    tile: FloorSteel
    contents: NFBaseWindow
  - !type:BoundaryWallDunGen
    wall: WallSolid
    cornerWall: WallReinforced
    tile: FloorSteel
  - !type:JunctionDunGen
    width: 1
    tile: FloorSteel
    contents: NFBaseAirlock
  - !type:JunctionDunGen
    width: 3
    tile: FloorSteel
    contents: NFBaseAirlock
  - !type:DockingPortDunGen
    minCount: 2
    maxCount: 3
  - !type:PrototypeDunGen
    proto: HorizonDerelictFurnishWreck
    inheritDungeons: Last
  - !type:CorridorLightsDunGen
    table: HorizonDerelictLights
    spacing: 7
    chance: 1
";

    private sealed record GenerationResult(
        EntityUid Map,
        EntityUid Grid,
        Dungeon Dungeon,
        Exception? Error);

    /// <summary>
    /// Creates an empty map (no biome/atmosphere/gravity) with a separate grid, like the open-space expedition does,
    /// and builds the given dungeon config on it.
    /// </summary>
    private static async Task<GenerationResult> GenerateInSpace(TestPair pair, string configId, int seed)
    {
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var mapManager = server.ResolveDependency<IMapManager>();
        var mapSystem = entMan.System<SharedMapSystem>();
        var dungeonSystem = entMan.System<DungeonSystem>();

        EntityUid map = default;
        EntityUid grid = default;
        Task<List<Dungeon>>? task = null;

        await server.WaitPost(() =>
        {
            map = mapSystem.CreateMap(out var mapId);
            var station = mapManager.CreateGridEntity(mapId);
            grid = station.Owner;
            var config = protoMan.Index<DungeonConfigPrototype>(configId);
            task = dungeonSystem.GenerateDungeonAsync(config, configId, grid, station.Comp, Vector2i.Zero, seed);
        });

        for (var i = 0; i < 4000 && !task!.IsCompleted; i++)
        {
            await server.WaitRunTicks(1);
        }

        Assert.That(task!.IsCompleted, $"{configId} (seed {seed}) did not finish generating");

        if (task.IsFaulted)
            return new GenerationResult(map, grid, new Dungeon(), task.Exception?.InnerException ?? task.Exception);

        // Let spawners and deferred deletions settle.
        await server.WaitRunTicks(5);
        var dungeons = await task;
        return new GenerationResult(map, grid, dungeons.First(), null);
    }

    /// <summary>
    /// 1. Everything my YAML points at exists in the real prototype manager (the class of bug that crashed the
    /// first in-game run: an id that existed in the files but not as a spawnable entity).
    /// </summary>
    [Test]
    public async Task FurnishingPrototypesResolve()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var tileDefMan = server.ResolveDependency<ITileDefinitionManager>();

        await server.WaitAssertion(() =>
        {
            var problems = new List<string>();

            void CheckEntity(string owner, string id)
            {
                if (!protoMan.TryIndex<EntityPrototype>(id, out var proto))
                    problems.Add($"{owner}: entity '{id}' does not exist");
                else if (proto.Abstract)
                    problems.Add($"{owner}: entity '{id}' is abstract");
            }

            var checkedTables = new HashSet<string>();

            void CheckSelector(string owner, EntityTableSelector selector)
            {
                switch (selector)
                {
                    case EntSelector ent:
                        CheckEntity(owner, ent.Id);
                        break;
                    case NestedSelector nested:
                        CheckTable(owner, nested.TableId);
                        break;
                    case GroupSelector group:
                        foreach (var child in group.Children)
                            CheckSelector(owner, child);
                        break;
                    case AllSelector all:
                        foreach (var child in all.Children)
                            CheckSelector(owner, child);
                        break;
                }
            }

            // Walks the whole table so ids that Frontier migrated away (they exist in files but not as prototypes)
            // are caught here and not as a random spawn failure in game.
            void CheckTable(string owner, string? id)
            {
                if (id == null)
                    return;

                if (!protoMan.TryIndex<EntityTablePrototype>(id, out var table))
                {
                    problems.Add($"{owner}: entity table '{id}' does not exist");
                    return;
                }

                if (checkedTables.Add(id))
                    CheckSelector($"{owner} > {id}", table.Table);
            }

            void CheckDecal(string owner, string id)
            {
                if (!protoMan.HasIndex<DecalPrototype>(id))
                    problems.Add($"{owner}: decal '{id}' does not exist");
            }

            var groups = 0;

            foreach (var group in protoMan.EnumeratePrototypes<FurnitureGroupPrototype>())
            {
                groups++;

                foreach (var member in group.Members)
                {
                    if (member.Table != null)
                        CheckTable(group.ID, member.Table);
                    else
                        CheckEntity(group.ID, member.Proto);

                    CheckTable(group.ID, member.OnTop);
                }

                foreach (var decal in group.Decals)
                {
                    CheckDecal(group.ID, decal.Id);
                }
            }

            var archetypes = 0;

            foreach (var arch in protoMan.EnumeratePrototypes<RoomArchetypePrototype>())
            {
                archetypes++;
                var entries = arch.Entries.Concat(arch.Stories.SelectMany(s => s.Entries));

                foreach (var entry in entries)
                {
                    if (!protoMan.HasIndex<FurnitureGroupPrototype>(entry.Group))
                        problems.Add($"{arch.ID}: group '{entry.Group}' does not exist");
                }

                foreach (var litter in arch.Litter.Concat(arch.Stories.SelectMany(s => s.Litter)))
                {
                    CheckTable(arch.ID, litter.Table);
                }

                CheckTable(arch.ID, arch.GapFiller);

                foreach (var floor in arch.Floors)
                {
                    if (!tileDefMan.TryGetDefinition(floor, out _))
                        problems.Add($"{arch.ID}: floor tile '{floor}' does not exist");
                }

                foreach (var rule in arch.Decals.Concat(arch.Stories.SelectMany(s => s.Decals)))
                {
                    foreach (var decal in rule.Decals.Concat(rule.Cardinal.Values).Concat(rule.Corner.Values))
                    {
                        CheckDecal(arch.ID, decal);
                    }
                }
            }

            TestContext.Out.WriteLine($"Checked {groups} furniture groups and {archetypes} room archetypes.");
            Assert.That(groups, Is.GreaterThan(100));
            Assert.That(archetypes, Is.GreaterThanOrEqualTo(90));
            Assert.That(problems, Is.Empty, string.Join("\n", problems));
        });

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// 2. Every derelict station variant generates on a grid in empty space without errors (the test log fails on any
    /// error, e.g. a furniture prototype that cannot be spawned), with enough rooms, and reports what the decay did:
    /// how many grids the breaches split the station into and whether the station holds any air.
    /// </summary>
    [Test]
    [TestCaseSource(nameof(DerelictConfigs))]
    public async Task DerelictStationGenerates(string configId)
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var mapManager = server.ResolveDependency<IMapManager>();
        var mapSystem = entMan.System<SharedMapSystem>();
        var atmosphere = entMan.System<AtmosphereSystem>();

        foreach (var seed in Seeds)
        {
            var result = await GenerateInSpace(pair, configId, seed);
            Assert.That(result.Error, Is.Null, $"{configId} seed {seed} threw: {result.Error}");

            await server.WaitAssertion(() =>
            {
                var dungeon = result.Dungeon;
                var mapId = entMan.GetComponent<MapComponent>(result.Map).MapId;
                var grids = mapManager.GetAllGrids(mapId).ToList();
                var tiles = grids.Sum(g => mapSystem.GetAllTiles(g.Owner, g.Comp).Count());

                var spaceInRooms = 0;
                var mainGrid = entMan.GetComponent<MapGridComponent>(result.Grid);

                foreach (var room in dungeon.Rooms)
                {
                    foreach (var tile in room.Tiles)
                    {
                        if (!mapSystem.TryGetTileRef(result.Grid, mainGrid, tile, out var tileRef) || tileRef.Tile.IsEmpty)
                            spaceInRooms++;
                    }
                }

                // Air on the station: sample the first room tile that still exists.
                var pressure = -1f;
                var sample = dungeon.Rooms.SelectMany(r => r.Tiles)
                    .FirstOrDefault(t => mapSystem.TryGetTileRef(result.Grid, mainGrid, t, out var tr) && !tr.Tile.IsEmpty);
                var mixture = atmosphere.GetTileMixture(
                    new Entity<GridAtmosphereComponent?, GasTileOverlayComponent?>(result.Grid, null, null),
                    null,
                    sample);

                if (mixture != null)
                    pressure = mixture.Pressure;

                TestContext.Out.WriteLine(
                    $"{configId} seed {seed}: {dungeon.Rooms.Count} rooms, {dungeon.CorridorTiles.Count} corridor tiles, " +
                    $"{tiles} tiles on {grids.Count} grid(s) after decay, room tiles missing on the main grid: {spaceInRooms}, " +
                    $"grid atmosphere: {entMan.HasComponent<GridAtmosphereComponent>(result.Grid)}, " +
                    $"pressure in a room: {(pressure < 0 ? "no air data" : $"{pressure:0.0} kPa")}");

                Assert.Multiple(() =>
                {
                    Assert.That(dungeon.Rooms.Count, Is.GreaterThanOrEqualTo(6), "too few rooms");
                    Assert.That(dungeon.Rooms.All(r => r.Entrances.Count > 0), "a room has no door");
                    // Open space: nothing planet-like on the map itself.
                    Assert.That(entMan.HasComponent<BiomeComponent>(result.Map), Is.False, "map has a biome");
                    Assert.That(entMan.HasComponent<MapAtmosphereComponent>(result.Map), Is.False, "map has an atmosphere");
                    Assert.That(entMan.TryGetComponent<GravityComponent>(result.Map, out var gravity) && gravity.Enabled, Is.False, "map has gravity");
                    // Rooms must not list tiles that the decay blew out (mission targets are placed from these).
                    Assert.That(spaceInRooms, Is.EqualTo(0), "rooms still list tiles that are space now / split off");
                });
            });
        }

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// 3. The intact station (before decay): every free floor tile can be walked to (doors count as passable, solid
    /// anchored furniture and walls do not), every room entrance has a door, no door shares a tile with a wall, and
    /// wall lights have a wall (or other airtight structure) behind them.
    /// </summary>
    [Test]
    public async Task IntactStationLayoutIsSound()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var mapSystem = entMan.System<SharedMapSystem>();
        var tagSystem = entMan.System<TagSystem>();
        var report = new StringBuilder();

        var lightProtos = new HashSet<string>
        {
            "AlwaysPoweredWallLight", "AlwaysPoweredlightOrange", "AlwaysPoweredlightRed", "EmergencyLight",
        };

        var worstReach = 1.0;
        var lightsChecked = 0;
        var lightsWrong = 0;

        foreach (var seed in new[] { 1, 2, 3, 4, 5, 6 })
        {
            var result = await GenerateInSpace(pair, "HorizonTestStationIntact", seed);
            Assert.That(result.Error, Is.Null, $"seed {seed} threw: {result.Error}");

            await server.WaitAssertion(() =>
            {
                var grid = entMan.GetComponent<MapGridComponent>(result.Grid);
                var dungeon = result.Dungeon;

                bool HasAnchored(Vector2i tile, Func<EntityUid, bool> predicate)
                {
                    var anchored = mapSystem.GetAnchoredEntitiesEnumerator(result.Grid, grid, tile);

                    while (anchored.MoveNext(out var uid))
                    {
                        if (predicate(uid.Value))
                            return true;
                    }

                    return false;
                }

                bool IsDoor(EntityUid uid) => entMan.HasComponent<DoorComponent>(uid);
                bool IsWall(EntityUid uid) => tagSystem.HasTag(uid, WallTag);

                bool Blocks(EntityUid uid)
                {
                    if (IsDoor(uid) || !entMan.TryGetComponent<PhysicsComponent>(uid, out var physics))
                        return false;

                    return physics.CanCollide && physics.Hard &&
                           (physics.CollisionLayer & (int) CollisionGroup.Impassable) != 0;
                }

                // Walkability.
                var floor = mapSystem.GetAllTiles(result.Grid, grid).Select(t => t.GridIndices).ToHashSet();
                var free = floor.Where(t => !HasAnchored(t, Blocks)).ToHashSet();
                var start = dungeon.CorridorTiles.First(t => free.Contains(t));
                var reached = new HashSet<Vector2i> { start };
                var open = new Stack<Vector2i>();
                open.Push(start);

                while (open.Count > 0)
                {
                    var current = open.Pop();

                    foreach (var dir in new[] { new Vector2i(1, 0), new Vector2i(-1, 0), new Vector2i(0, 1), new Vector2i(0, -1) })
                    {
                        var next = current + dir;

                        if (free.Contains(next) && reached.Add(next))
                            open.Push(next);
                    }
                }

                var roomFree = dungeon.Rooms.SelectMany(r => r.Tiles).Where(free.Contains).ToList();
                var roomReached = roomFree.Count(reached.Contains);
                var reach = roomFree.Count == 0 ? 1.0 : (double) roomReached / roomFree.Count;
                worstReach = Math.Min(worstReach, reach);

                // Doors.
                var entrances = dungeon.Rooms.SelectMany(r => r.Entrances).Distinct().ToList();
                var doorless = entrances.Count(e => !HasAnchored(e, IsDoor));
                var doorInWall = floor.Count(t => HasAnchored(t, IsDoor) && HasAnchored(t, IsWall));

                // Lights: the tile behind a light (opposite to where it faces) must be a wall / window / door.
                var query = entMan.EntityQueryEnumerator<MetaDataComponent, TransformComponent>();

                while (query.MoveNext(out var uid, out var meta, out var xform))
                {
                    if (xform.GridUid != result.Grid || meta.EntityPrototype == null || !lightProtos.Contains(meta.EntityPrototype.ID))
                        continue;

                    var tile = mapSystem.LocalToTile(result.Grid, grid, xform.Coordinates);
                    var facing = xform.LocalRotation.ToWorldVec();
                    var behind = tile - new Vector2i((int) MathF.Round(facing.X), (int) MathF.Round(facing.Y));
                    var ok = !floor.Contains(behind) ||
                             HasAnchored(behind, u => entMan.HasComponent<AirtightComponent>(u) || IsWall(u));

                    lightsChecked++;

                    if (!ok)
                        lightsWrong++;
                }

                // Docks: each docking airlock faces open space and has an airlock behind it.
                var docks = 0;
                var docksWrong = 0;
                var dockQuery = entMan.EntityQueryEnumerator<DockingComponent, TransformComponent>();

                while (dockQuery.MoveNext(out _, out _, out var dockXform))
                {
                    if (dockXform.GridUid != result.Grid)
                        continue;

                    docks++;
                    var dockTile = mapSystem.LocalToTile(result.Grid, grid, dockXform.Coordinates);
                    var outward = dockXform.LocalRotation.RotateVec(new Vector2(0f, -1f));
                    var step = new Vector2i((int) MathF.Round(outward.X), (int) MathF.Round(outward.Y));

                    if (floor.Contains(dockTile + step) || !HasAnchored(dockTile - step, IsDoor))
                        docksWrong++;
                }

                report.AppendLine($"seed {seed}: docks {docks} (wrong: {docksWrong})");

                report.AppendLine($"seed {seed}: {dungeon.Rooms.Count} rooms, room floor reachable {reach:P1} " +
                                  $"({roomReached}/{roomFree.Count}), entrances {entrances.Count} (without door: {doorless}), " +
                                  $"door+wall on one tile: {doorInWall}");

                Assert.Multiple(() =>
                {
                    Assert.That(doorless, Is.EqualTo(0), $"seed {seed}: room entrances without a door");
                    Assert.That(doorInWall, Is.EqualTo(0), $"seed {seed}: a door and a wall on the same tile");
                    Assert.That(docks, Is.GreaterThanOrEqualTo(2), $"seed {seed}: no docking port on the hull");
                    Assert.That(docksWrong, Is.EqualTo(0), $"seed {seed}: a dock does not face space or has no airlock behind");
                });
            });
        }

        TestContext.Out.WriteLine(report.ToString());
        TestContext.Out.WriteLine($"Lights checked: {lightsChecked}, without a wall behind them: {lightsWrong}");

        Assert.Multiple(() =>
        {
            Assert.That(worstReach, Is.GreaterThanOrEqualTo(0.95), "part of the rooms cannot be walked to");
            Assert.That(lightsChecked, Is.GreaterThan(0), "no lights were placed");
            Assert.That(lightsWrong, Is.LessThanOrEqualTo(lightsChecked / 10), "lights face the wrong way");
        });

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// 4. The real expedition job for an open-space mission: the map is empty space, the station is a separate grid,
    /// and the mission targets are spawned on the station.
    /// </summary>
    [Test]
    public async Task SpaceExpeditionSpawnsDerelictStation()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var mapManager = server.ResolveDependency<IMapManager>();
        var salvage = entMan.System<SalvageSystem>();
        var mapSystem = entMan.System<SharedMapSystem>();

        SalvageMissionParams? missionParams = null;
        SalvageMission? mission = null;
        SpawnSalvageMissionJob? job = null;
        var queue = new JobQueue(0.005);

        await server.WaitPost(() =>
        {
            var difficulty = protoMan.Index<SalvageDifficultyPrototype>("NFModerate");

            // Find a seed whose mission rolls the open-space biome.
            for (var seed = 0; seed < 5000 && mission == null; seed++)
            {
                var candidate = salvage.GetMission(SalvageMissionType.Destruction, difficulty, seed);

                if (candidate.Biome != "HorizonSpace")
                    continue;

                mission = candidate;
                missionParams = new SalvageMissionParams
                {
                    Index = 1,
                    Seed = seed,
                    Difficulty = difficulty.ID,
                    MissionType = SalvageMissionType.Destruction,
                };
            }

            Assert.That(mission, Is.Not.Null, "no seed rolled the HorizonSpace biome");

            // A bare station entity: no grids, so the job skips the shuttle FTL.
            var station = entMan.SpawnEntity(null, MapCoordinates.Nullspace);
            entMan.AddComponent<StationDataComponent>(station);

            job = new SpawnSalvageMissionJob(
                0.005,
                entMan,
                server.ResolveDependency<IGameTiming>(),
                server.ResolveDependency<ILogManager>(),
                protoMan,
                entMan.System<AnchorableSystem>(),
                entMan.System<BiomeSystem>(),
                entMan.System<DungeonSystem>(),
                entMan.System<MetaDataSystem>(),
                mapSystem,
                entMan.System<StationSystem>(),
                entMan.System<ShuttleSystem>(),
                salvage,
                station,
                EntityUid.Invalid, // no shuttle
                null,
                missionParams!,
                CancellationToken.None);

            queue.EnqueueJob(job);
        });

        for (var i = 0; i < 6000 && !job!.AsTask.IsCompleted; i++)
        {
            await server.WaitPost(() => queue.Process());
            await server.WaitRunTicks(1);
        }

        Assert.That(job!.AsTask.IsCompleted, "the expedition job did not finish");
        Assert.That(job.Exception, Is.Null, $"the expedition job threw: {job.Exception}");
        Assert.That(job.Result, Is.True, "the expedition job reported failure");

        var expeditionMaps = 0;
        await server.WaitPost(() =>
        {
            var q = entMan.AllEntityQueryEnumerator<SalvageExpeditionComponent>();
            while (q.MoveNext(out _, out _))
                expeditionMaps++;
        });
        TestContext.Out.WriteLine($"Expedition maps right after the job: {expeditionMaps}");

        await server.WaitRunTicks(5);

        await server.WaitAssertion(() =>
        {
            // The expedition map is the one with the expedition component.
            var expeditionQuery = entMan.AllEntityQueryEnumerator<SalvageExpeditionComponent>();
            Assert.That(expeditionQuery.MoveNext(out var map, out _), "no expedition map");

            var mapId = entMan.GetComponent<MapComponent>(map).MapId;
            var grids = mapManager.GetAllGrids(mapId).ToList();
            var biggest = grids.OrderByDescending(g => mapSystem.GetAllTiles(g.Owner, g.Comp).Count()).First();
            var stationTiles = mapSystem.GetAllTiles(biggest.Owner, biggest.Comp).Count();

            var targets = new List<EntityUid>();

            if (entMan.TryGetComponent<SalvageDestructionExpeditionComponent>(map, out var destruction))
                targets.AddRange(destruction.Structures);

            if (entMan.TryGetComponent<SalvageEliminationExpeditionComponent>(map, out var elimination))
                targets.AddRange(elimination.Megafauna);

            var targetsOnGrid = targets.Count(t =>
                entMan.TryGetComponent<TransformComponent>(t, out var xform) && xform.GridUid != null);

            TestContext.Out.WriteLine(
                $"Mission seed {missionParams!.Seed}: dungeon {mission!.Dungeon}, air {mission.Air}, modifiers [{string.Join(", ", mission.Modifiers)}]; " +
                $"{grids.Count} grid(s) on the map, station {entMan.GetComponent<MetaDataComponent>(biggest.Owner).EntityName} with {stationTiles} tiles; " +
                $"targets {targets.Count}, on a grid: {targetsOnGrid}");

            Assert.Multiple(() =>
            {
                Assert.That(mission.Dungeon, Does.StartWith("HorizonDerelict"), "space mission picked a planet dungeon");
                Assert.That(mission.Air, Is.EqualTo(SharedSalvageSystem.SpaceAirMod.Id), "space mission should read as vacuum");
                Assert.That(entMan.HasComponent<MapGridComponent>(map), Is.False, "the space map itself became a grid");
                Assert.That(entMan.HasComponent<BiomeComponent>(map), Is.False, "the space map has a biome");
                Assert.That(entMan.HasComponent<MapAtmosphereComponent>(map), Is.False, "the space map has an atmosphere");
                Assert.That(entMan.TryGetComponent<GravityComponent>(map, out var gravity) && gravity.Enabled, Is.False, "the space map has gravity");
                Assert.That(stationTiles, Is.GreaterThan(300), "the station grid is (almost) empty");
                Assert.That(targets.Count, Is.GreaterThan(0), "no mission targets were spawned");
                Assert.That(targetsOnGrid, Is.EqualTo(targets.Count), "a mission target floats in space");
            });
        });

        await pair.CleanReturnAsync();
    }

    /// <summary>
    /// 5. The planet variant (map-grid, used by the Grasslands expedition) still generates cleanly.
    /// </summary>
    [Test]
    public async Task PlanetComplexGenerates()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var mapSystem = entMan.System<SharedMapSystem>();
        var dungeonSystem = entMan.System<DungeonSystem>();

        Task<List<Dungeon>>? task = null;

        await server.WaitPost(() =>
        {
            var map = mapSystem.CreateMap(out _);
            var grid = entMan.EnsureComponent<MapGridComponent>(map);
            var config = protoMan.Index<DungeonConfigPrototype>("HorizonFurnishedBsp");
            task = dungeonSystem.GenerateDungeonAsync(config, config.ID, map, grid, Vector2i.Zero, 3);
        });

        for (var i = 0; i < 4000 && !task!.IsCompleted; i++)
        {
            await server.WaitRunTicks(1);
        }

        Assert.That(task!.IsCompletedSuccessfully, $"planet complex failed: {task.Exception}");
        var planet = (await task!).First();
        TestContext.Out.WriteLine($"Planet complex: {planet.Rooms.Count} rooms");
        Assert.That(planet.Rooms.Count, Is.GreaterThanOrEqualTo(6));

        await pair.CleanReturnAsync();
    }
}
