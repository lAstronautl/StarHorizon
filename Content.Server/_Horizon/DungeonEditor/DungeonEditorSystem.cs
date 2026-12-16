using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Server.Procedural;
using Content.Shared._Horizon.DungeonEditor;
using Content.Shared.Maps;
using Content.Shared.Procedural;
using Content.Shared.Procedural.DungeonGenerators;
using Robust.Shared.Serialization.Manager;
using Robust.Server.Physics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.DungeonEditor;

/// <summary>
/// Builds dungeon editor layouts (atlas rooms + corridors, optionally on top of a generated preset) onto a grid.
/// The same code builds the live preview and the final dungeon, so what the admin sees is what gets spawned.
/// </summary>
public sealed class DungeonEditorSystem : EntitySystem
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly ITileDefinitionManager _tileDefs = default!;
    [Dependency] private readonly DungeonSystem _dungeon = default!;
    [Dependency] private readonly SharedMapSystem _maps = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;
    [Dependency] private readonly GridFixtureSystem _gridFixture = default!;
    [Dependency] private readonly ISerializationManager _serialization = default!;

    public static readonly EntProtoId CorridorWall = "WallSolid";
    public static readonly EntProtoId CorridorDoor = "Airlock";
    public static readonly ProtoId<ContentTileDefinition> CorridorFloor = "FloorSteel";

    private static readonly Vector2i[] Cardinals = { new(0, 1), new(1, 0), new(0, -1), new(-1, 0) };

    /// <summary>
    /// Tiles a room covers on the grid.
    /// </summary>
    public Box2i GetRect(DungeonEditorRoom room)
    {
        var size = _proto.TryIndex<DungeonRoomPrototype>(room.Proto, out var proto) ? proto.Size : Vector2i.One;
        return new Box2i(room.Origin, room.Origin + DungeonEditorRoom.Footprint(size, room.Rotation));
    }

    /// <summary>
    /// Generates a dungeon config on the grid (the "preset" an editor layout can start from).
    /// </summary>
    public Task<List<Dungeon>> GeneratePreset(EntityUid gridUid, MapGridComponent grid, string preset, int seed, Vector2i offset,
        IReadOnlyCollection<Vector2i>? shape = null)
    {
        DungeonConfig config = _proto.Index<DungeonConfigPrototype>(preset);

        if (shape is { Count: > 0 })
            config = WithShape(config, shape, offset);

        return _dungeon.GenerateDungeonAsync(config, preset, gridUid, grid, offset, seed);
    }

    /// <summary>
    /// True if the preset builds a station with corridors, i.e. it can be cut to a drawn outline.
    /// </summary>
    public bool SupportsShape(string preset)
    {
        return _proto.TryIndex<DungeonConfigPrototype>(preset, out var config)
               && config.Layers.Any(l => l is BspRoomDunGen { CorridorWidth: > 0 });
    }

    /// <summary>
    /// Copy of the config whose station generators (<see cref="BspRoomDunGen"/> in corridor mode) are cut to the
    /// drawn outline instead of their random shapes. Shape tiles are in grid coordinates, the mask is relative to
    /// <paramref name="offset"/> (where the dungeon is generated).
    /// </summary>
    public DungeonConfig WithShape(DungeonConfig source, IEnumerable<Vector2i> shape, Vector2i offset)
    {
        var mask = shape.Select(t => t - offset).ToList();
        var copy = new DungeonConfig
        {
            ReserveTiles = source.ReserveTiles,
            MinCount = source.MinCount,
            MaxCount = source.MaxCount,
            MinOffset = 0,
            MaxOffset = 0,
        };

        foreach (var layer in source.Layers)
        {
            if (layer is BspRoomDunGen { CorridorWidth: > 0 } bsp)
            {
                var gen = _serialization.CreateCopy(bsp, notNullableOverride: true);
                gen.Mask = mask;
                copy.Layers.Add(gen);
            }
            else
            {
                copy.Layers.Add(layer);
            }
        }

        return copy;
    }

    /// <summary>
    /// Spawns the atlas rooms. Later rooms overwrite earlier ones and anything already on their tiles (e.g. a preset).
    /// </summary>
    public void BuildRooms(EntityUid gridUid, MapGridComponent grid, IEnumerable<DungeonEditorRoom> rooms, Vector2i offset)
    {
        // Rooms are islands until the corridors join them: a split now would move half the room to another grid.
        grid.CanSplit = false;

        foreach (var room in rooms)
        {
            if (!_proto.TryIndex<DungeonRoomPrototype>(room.Proto, out var proto))
            {
                Log.Warning($"Dungeon editor: unknown room {room.Proto}");
                continue;
            }

            var footprint = DungeonEditorRoom.Footprint(proto.Size, room.Rotation);
            var center = (Vector2) (room.Origin + offset) + (Vector2) footprint / 2f;
            var matrix = Matrix3Helpers.CreateTransform(center, new Angle(Math.PI / 2 * room.Rotation));

            try
            {
                _dungeon.SpawnRoom(gridUid, grid, matrix, proto, clearExisting: true);
            }
            catch (Exception e)
            {
                Log.Error($"Dungeon editor: failed to spawn room {room.Proto}: {e}");
            }
        }
    }

    /// <summary>
    /// Works out corridor floor and the doors that cut through room walls.
    /// Auto: rooms are joined by a minimum spanning tree, each link is the shortest path around other rooms.
    /// Manual: painted tiles; painted tiles on a room edge become doors.
    /// </summary>
    public (HashSet<Vector2i> Corridor, HashSet<Vector2i> Doors) PlanCorridors(
        IReadOnlyList<DungeonEditorRoom> rooms,
        DungeonEditorCorridorMode mode,
        int width,
        IEnumerable<Vector2i> painted)
    {
        var corridor = new HashSet<Vector2i>();
        var doors = new HashSet<Vector2i>();
        var rects = rooms.Select(GetRect).ToList();
        var inRoom = new HashSet<Vector2i>();

        foreach (var rect in rects)
        {
            for (var x = rect.Left; x < rect.Right; x++)
            {
                for (var y = rect.Bottom; y < rect.Top; y++)
                {
                    inRoom.Add(new Vector2i(x, y));
                }
            }
        }

        if (mode == DungeonEditorCorridorMode.Manual)
        {
            foreach (var tile in painted)
            {
                if (!inRoom.Contains(tile))
                {
                    corridor.Add(tile);
                    continue;
                }

                // Painting onto the edge of a room opens a door there.
                if (rects.Any(r => r.ContainsTile(tile) && IsEdge(r, tile)))
                    doors.Add(tile);
            }

            return (corridor, doors);
        }

        if (rects.Count < 2)
            return (corridor, doors);

        // Prim's MST over room centres.
        var connected = new HashSet<int> { 0 };
        var links = new List<(int A, int B)>();

        while (connected.Count < rects.Count)
        {
            var best = (A: -1, B: -1, Dist: float.MaxValue);

            foreach (var a in connected)
            {
                for (var b = 0; b < rects.Count; b++)
                {
                    if (connected.Contains(b))
                        continue;

                    var dist = (rects[a].Center - rects[b].Center).LengthSquared();

                    if (dist < best.Dist)
                        best = (a, b, dist);
                }
            }

            connected.Add(best.B);
            links.Add((best.A, best.B));
        }

        // Search area: every room plus a margin, so paths can go around rooms but not wander off.
        var bounds = rects[0];

        foreach (var rect in rects)
        {
            bounds = bounds.Union(rect);
        }

        bounds = new Box2i(bounds.BottomLeft - new Vector2i(12, 12), bounds.TopRight + new Vector2i(12, 12));

        foreach (var (a, b) in links)
        {
            var (doorA, outA) = PickDoor(rects[a], rects[b].Center);
            var (doorB, outB) = PickDoor(rects[b], rects[a].Center);

            if (inRoom.Contains(outA) || inRoom.Contains(outB))
                continue;

            var path = FindPath(outA, outB, inRoom, corridor, bounds);

            if (path == null)
                continue;

            doors.Add(doorA);
            doors.Add(doorB);
            corridor.UnionWith(path);
        }

        if (width > 1)
        {
            var wide = new HashSet<Vector2i>(corridor);
            var radius = (width - 1) / 2;

            foreach (var tile in corridor)
            {
                for (var dx = -radius; dx <= radius; dx++)
                {
                    for (var dy = -radius; dy <= radius; dy++)
                    {
                        var next = tile + new Vector2i(dx, dy);

                        if (!inRoom.Contains(next))
                            wide.Add(next);
                    }
                }
            }

            corridor = wide;
        }

        return (corridor, doors);
    }

    /// <summary>
    /// Lays corridor floor, walls along it and airlocks where it meets the rooms.
    /// </summary>
    public void BuildCorridors(
        EntityUid gridUid,
        MapGridComponent grid,
        IReadOnlyList<DungeonEditorRoom> rooms,
        HashSet<Vector2i> corridor,
        HashSet<Vector2i> doors,
        Vector2i offset)
    {
        var floorDef = (ContentTileDefinition) _tileDefs[CorridorFloor];
        var floor = new Tile(floorDef.TileId);
        var rects = rooms.Select(GetRect).ToList();

        bool InRoom(Vector2i tile) => rects.Any(r => r.ContainsTile(tile));

        var walls = new HashSet<Vector2i>();

        foreach (var tile in corridor)
        {
            for (var dx = -1; dx <= 1; dx++)
            {
                for (var dy = -1; dy <= 1; dy++)
                {
                    var next = tile + new Vector2i(dx, dy);

                    if (!corridor.Contains(next) && !doors.Contains(next) && !InRoom(next))
                        walls.Add(next);
                }
            }
        }

        var tiles = new List<(Vector2i, Tile)>();

        foreach (var tile in corridor.Concat(walls).Concat(doors))
        {
            tiles.Add((tile + offset, floor));
        }

        // Clear whatever stands on the corridor (a preset, a room wall where the door goes).
        var toDelete = new List<EntityUid>();

        foreach (var tile in corridor.Concat(walls).Concat(doors))
        {
            var anchored = _maps.GetAnchoredEntitiesEnumerator(gridUid, grid, tile + offset);

            while (anchored.MoveNext(out var ent))
            {
                toDelete.Add(ent.Value);
            }
        }

        // Deleted now, not queued: the airlocks below go onto the same tiles in this tick.
        foreach (var ent in toDelete)
        {
            Del(ent);
        }

        _maps.SetTiles(gridUid, grid, tiles);

        foreach (var tile in walls)
        {
            Spawn(CorridorWall, _maps.GridTileToLocal(gridUid, grid, tile + offset));
        }

        foreach (var tile in doors)
        {
            var door = Spawn(CorridorDoor, _maps.GridTileToLocal(gridUid, grid, tile + offset));

            // Doors in a vertical wall (corridor to the east/west) are turned.
            var horizontal = corridor.Contains(tile + new Vector2i(1, 0)) || corridor.Contains(tile + new Vector2i(-1, 0));
            if (horizontal)
                _transform.SetLocalRotation(door, new Angle(Math.PI / 2));
        }
    }

    /// <summary>
    /// Full build used by "Apply": preset, then rooms over it, then corridors.
    /// </summary>
    public async Task Build(
        EntityUid gridUid,
        MapGridComponent grid,
        string? preset,
        int seed,
        IReadOnlyList<DungeonEditorRoom> rooms,
        DungeonEditorCorridorMode mode,
        int width,
        IEnumerable<Vector2i> painted,
        Vector2i offset,
        IReadOnlyCollection<Vector2i>? shape = null)
    {
        if (preset != null)
            await GeneratePreset(gridUid, grid, preset, seed, offset, shape);

        BuildRooms(gridUid, grid, rooms, offset);
        var (corridor, doors) = PlanCorridors(rooms, mode, width, painted);
        BuildCorridors(gridUid, grid, rooms, corridor, doors, offset);

        // Done: parts nothing connects become their own grids, like generated dungeons.
        grid.CanSplit = true;
        _gridFixture.CheckSplits(gridUid);
    }

    private static bool IsEdge(Box2i rect, Vector2i tile)
    {
        return tile.X == rect.Left || tile.X == rect.Right - 1 || tile.Y == rect.Bottom || tile.Y == rect.Top - 1;
    }

    /// <summary>
    /// Door on the side of the room that faces the other room, as close to it as the wall allows (corners excluded).
    /// Returns the door tile (on the room edge) and the first corridor tile outside it.
    /// </summary>
    private static (Vector2i Door, Vector2i Out) PickDoor(Box2i rect, Vector2 towards)
    {
        var delta = towards - rect.Center;

        if (MathF.Abs(delta.X) >= MathF.Abs(delta.Y))
        {
            var y = Math.Clamp((int) MathF.Floor(towards.Y), rect.Bottom + 1, Math.Max(rect.Bottom + 1, rect.Top - 2));
            return delta.X >= 0
                ? (new Vector2i(rect.Right - 1, y), new Vector2i(rect.Right, y))
                : (new Vector2i(rect.Left, y), new Vector2i(rect.Left - 1, y));
        }

        var x = Math.Clamp((int) MathF.Floor(towards.X), rect.Left + 1, Math.Max(rect.Left + 1, rect.Right - 2));
        return delta.Y >= 0
            ? (new Vector2i(x, rect.Top - 1), new Vector2i(x, rect.Top))
            : (new Vector2i(x, rect.Bottom), new Vector2i(x, rect.Bottom - 1));
    }

    /// <summary>
    /// BFS around the rooms. Existing corridor tiles are free, so links share corridors where they can.
    /// </summary>
    private static List<Vector2i>? FindPath(Vector2i start, Vector2i end, HashSet<Vector2i> blocked,
        HashSet<Vector2i> existing, Box2i bounds)
    {
        var previous = new Dictionary<Vector2i, Vector2i> { [start] = start };
        var queue = new Queue<Vector2i>();
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            var tile = queue.Dequeue();

            if (tile == end)
            {
                var path = new List<Vector2i>();

                while (tile != start)
                {
                    path.Add(tile);
                    tile = previous[tile];
                }

                path.Add(start);
                return path;
            }

            // Prefer continuing straight to keep corridors from zig-zagging.
            foreach (var dir in Cardinals.OrderBy(d => existing.Contains(tile + d) ? 0 : 1))
            {
                var next = tile + dir;

                if (previous.ContainsKey(next) || blocked.Contains(next) || !bounds.Contains(next))
                    continue;

                previous[next] = tile;
                queue.Enqueue(next);
            }
        }

        return null;
    }
}
