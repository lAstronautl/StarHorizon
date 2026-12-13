using System.Collections.Generic;
using System.Linq;
using Content.Client._Horizon.DungeonEditor;
using Content.IntegrationTests.Pair;
using Content.Server._Horizon.DungeonEditor;
using Content.Shared._Horizon.DungeonEditor;
using Content.Shared.Doors.Components;
using Content.Shared.Procedural;
using Content.Shared.Tag;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// The admin dungeon editor: layouts build on a real grid, auto corridors join the rooms through doors,
/// presets build under the rooms, the window opens on the client and the preview map reaches the client.
/// </summary>
[TestFixture]
public sealed class DungeonEditorTests
{
    private const string Room = "NFSnowyLab17x5a";
    private static readonly ProtoId<TagPrototype> WallTag = "Wall";

    [Test]
    public async Task LayoutBuildsWithConnectedCorridors()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var mapManager = server.ResolveDependency<IMapManager>();
        var protoMan = server.ResolveDependency<IPrototypeManager>();
        var mapSystem = entMan.System<SharedMapSystem>();
        var editor = entMan.System<DungeonEditorSystem>();
        var tags = entMan.System<TagSystem>();

        await server.WaitAssertion(() =>
        {
            Assert.That(protoMan.HasIndex<DungeonRoomPrototype>(Room), $"test room {Room} is gone");

            mapSystem.CreateMap(out var mapId);
            var grid = mapManager.CreateGridEntity(mapId);

            // Two rooms far apart and a turned one off to the side: the corridors must reach all three.
            var rooms = new List<DungeonEditorRoom>
            {
                new(1, Room, new Vector2i(0, 0), 0),
                new(2, Room, new Vector2i(0, 24), 0),
                new(3, Room, new Vector2i(30, 6), 1),
            };

            editor.BuildRooms(grid.Owner, grid.Comp, rooms, Vector2i.Zero);
            var (corridor, doors) = editor.PlanCorridors(rooms, DungeonEditorCorridorMode.Auto, 3, Enumerable.Empty<Vector2i>());
            editor.BuildCorridors(grid.Owner, grid.Comp, rooms, corridor, doors, Vector2i.Zero);

            Assert.That(corridor, Is.Not.Empty, "auto corridors planned nothing");
            Assert.That(doors, Has.Count.GreaterThanOrEqualTo(4), "every link needs a door at both rooms");

            // Every room footprint got floor.
            foreach (var room in rooms)
            {
                var rect = editor.GetRect(room);
                var center = new Vector2i((int) rect.Center.X, (int) rect.Center.Y);
                Assert.That(mapSystem.TryGetTileRef(grid.Owner, grid.Comp, center, out var tile) && !tile.Tile.IsEmpty,
                    $"room {room.Id} has no floor in the middle");
            }

            bool HasAnchored(Vector2i tile, System.Func<EntityUid, bool> pred)
            {
                var anchored = mapSystem.GetAnchoredEntitiesEnumerator(grid.Owner, grid.Comp, tile);

                while (anchored.MoveNext(out var ent))
                {
                    if (pred(ent.Value))
                        return true;
                }

                return false;
            }

            var doorCount = doors.Count(d => HasAnchored(d, e => entMan.HasComponent<DoorComponent>(e)));
            Assert.That(doorCount, Is.EqualTo(doors.Count), "a planned door has no airlock");

            // Walk the corridor from every door without crossing a wall; rooms whose doors meet are joined.
            // All rooms must end up joined (doors of one room connect through the room itself).
            var passable = corridor.Concat(doors).ToHashSet();
            var rects = rooms.Select(editor.GetRect).ToList();
            var group = Enumerable.Range(0, rooms.Count).ToArray();

            int Find(int i) => group[i] == i ? i : group[i] = Find(group[i]);

            int RoomOf(Vector2i door) => rects.FindIndex(r => r.ContainsTile(door));

            foreach (var start in doors)
            {
                var seen = new HashSet<Vector2i> { start };
                var queue = new Queue<Vector2i>();
                queue.Enqueue(start);

                while (queue.Count > 0)
                {
                    var tile = queue.Dequeue();

                    foreach (var dir in new[] { new Vector2i(1, 0), new Vector2i(-1, 0), new Vector2i(0, 1), new Vector2i(0, -1) })
                    {
                        var next = tile + dir;

                        if (!passable.Contains(next) || !seen.Add(next))
                            continue;

                        if (HasAnchored(next, e => tags.HasTag(e, WallTag)))
                            continue;

                        // Stop at doors: the corridor leads into that room.
                        if (doors.Contains(next))
                        {
                            group[Find(RoomOf(start))] = Find(RoomOf(next));
                            continue;
                        }

                        queue.Enqueue(next);
                    }
                }
            }

            Assert.That(Enumerable.Range(0, rooms.Count).Select(Find).Distinct().Count(), Is.EqualTo(1),
                "the corridors do not join every room");

            // Painting manual corridors: painted tiles become corridor, painted room edges become doors.
            var edge = new Vector2i(8, 4);
            var painted = new[] { new Vector2i(8, 5), new Vector2i(8, 6), edge };
            var (manual, manualDoors) = editor.PlanCorridors(rooms, DungeonEditorCorridorMode.Manual, 1, painted);
            Assert.That(manual, Is.EquivalentTo(new[] { new Vector2i(8, 5), new Vector2i(8, 6) }));
            Assert.That(manualDoors, Is.EquivalentTo(new[] { edge }));
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task LayoutBuildsOverPreset()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var entMan = server.ResolveDependency<IEntityManager>();
        var mapManager = server.ResolveDependency<IMapManager>();
        var mapSystem = entMan.System<SharedMapSystem>();
        var editor = entMan.System<DungeonEditorSystem>();

        Task? build = null;
        Entity<MapGridComponent> grid = default;

        await server.WaitPost(() =>
        {
            mapSystem.CreateMap(out var mapId);
            grid = mapManager.CreateGridEntity(mapId);
            var rooms = new List<DungeonEditorRoom> { new(1, Room, new Vector2i(90, 0), 0) };
            build = editor.Build(grid.Owner, grid.Comp, "HorizonDerelictHabitat", 5, rooms,
                DungeonEditorCorridorMode.Auto, 3, Enumerable.Empty<Vector2i>(), Vector2i.Zero);
        });

        for (var i = 0; i < 4000 && !build!.IsCompleted; i++)
        {
            await server.WaitRunTicks(1);
        }

        Assert.That(build!.IsCompleted, "building over a preset did not finish");
        await build;

        await server.WaitAssertion(() =>
        {
            var tiles = mapSystem.GetAllTiles(grid.Owner, grid.Comp).Count();
            Assert.That(tiles, Is.GreaterThan(1000), "the preset did not generate");
            // Nothing connects the lone room to the preset, so after the build it splits off into its own grid.
            var mapId = entMan.GetComponent<TransformComponent>(grid.Owner).MapID;
            var roomPoint = new System.Numerics.Vector2(98.5f, 2.5f);
            var found = mapManager.TryFindGridAt(mapId, roomPoint, out var roomGrid, out var roomGridComp) &&
                        mapSystem.TryGetTileRef(roomGrid, roomGridComp, mapSystem.WorldToTile(roomGrid, roomGridComp, roomPoint), out var tile) &&
                        !tile.Tile.IsEmpty;
            Assert.That(found, "the room next to the preset is missing");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task EditorOpensWithPreview()
    {
        await using var pair = await PoolManager.GetServerClient(new PoolSettings { Dirty = true, Connected = true, FailureLogLevel = LogLevel.Error });
        var server = pair.Server;
        var client = pair.Client;
        var serverEnt = server.ResolveDependency<IEntityManager>();
        var clientEnt = client.ResolveDependency<IEntityManager>();

        // The window builds on its own (room database, presets, controls).
        await client.WaitPost(() =>
        {
            var window = new DungeonEditorWindow();
            window.OpenCentered();
            window.Close();
        });

        // The admin command opens the editor; the preview map must exist and be sent to this client.
        await pair.WaitClientCommand("dungeoneditor");
        await pair.RunTicksSync(10);

        EntityUid previewMap = default;

        await server.WaitAssertion(() =>
        {
            var query = serverEnt.AllEntityQueryEnumerator<MapComponent, MetaDataComponent>();

            while (query.MoveNext(out var uid, out _, out var meta))
            {
                if (meta.EntityName == "Dungeon editor preview")
                    previewMap = uid;
            }

            Assert.That(previewMap, Is.Not.EqualTo(EntityUid.Invalid), "the editor did not create its preview map");
        });

        var netMap = serverEnt.GetNetEntity(previewMap);

        await client.WaitAssertion(() =>
        {
            Assert.That(clientEnt.TryGetEntity(netMap, out _), "the preview map was not sent to the admin");
        });

        await pair.CleanReturnAsync();
    }
}
