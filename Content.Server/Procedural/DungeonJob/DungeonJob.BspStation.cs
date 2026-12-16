using System.Numerics;
using System.Threading.Tasks;
using Content.Shared.Maps;
using Content.Shared.Procedural;
using Content.Shared.Procedural.DungeonGenerators;
using Robust.Shared.Map;
using Robust.Shared.Random;

namespace Content.Server.Procedural.DungeonJob;

public sealed partial class DungeonJob
{
    private static readonly Vector2i[] BspCardinals = { new(0, 1), new(1, 0), new(0, -1), new(-1, 0) };

    /// <summary>
    /// Corridor mode of <see cref="BspRoomDunGen"/>: rooms fill their BSP cells, hallways run along every split, the
    /// layout is cut to a random <see cref="BspStationShape"/> (rotated/mirrored) and only the largest connected part is
    /// kept, so every room can be walked to from every other one.
    /// </summary>
    private async Task<Dungeon> GenerateBspStation(
        BspRoomDunGen gen,
        BspNode root,
        int areaX,
        int areaY,
        Vector2i size,
        HashSet<Vector2i>? mask,
        int corridorWidth,
        ContentTileDefinition tileDef,
        HashSet<Vector2i> reservedTiles,
        Random random)
    {
        var leaves = new List<BspNode>();
        BspLeaves(root, leaves);

        var fullCorridor = new HashSet<Vector2i>();
        BspCarve(root, areaX, areaY, size.X, size.Y, corridorWidth, fullCorridor);
        fullCorridor.ExceptWith(reservedTiles);

        var shape = gen.Shapes.Count > 0 ? gen.Shapes[random.Next(gen.Shapes.Count)] : BspStationShape.Rectangle;
        var rotation = random.Next(4);
        var mirror = random.Prob(0.5f);

        // Horizon: a hand-drawn outline is used as drawn.
        if (mask != null)
        {
            rotation = 0;
            mirror = false;
        }

        var layout = BspStationLayout(gen, leaves, fullCorridor, areaX, areaY, size, mask, shape, rotation, mirror, reservedTiles, random);

        // A shape that leaves too little of the station falls back to the full rectangle.
        // A hand-drawn one only does when nothing at all fits in it.
        if (mask == null ? layout.Rooms.Count < gen.MinRooms && shape != BspStationShape.Rectangle : layout.Rooms.Count == 0)
        {
            _sawmill.Debug($"Station shape {(mask != null ? "custom" : shape)} kept only {layout.Rooms.Count} rooms, using the full rectangle");
            layout = BspStationLayout(gen, leaves, fullCorridor, areaX, areaY, size, null, BspStationShape.Rectangle, 0, false, reservedTiles, random);
        }

        var dungeon = new Dungeon();
        var setTiles = new List<(Vector2i, Tile)>();

        foreach (var (leaf, doors) in layout.Rooms)
        {
            var roomTiles = new HashSet<Vector2i>(leaf.RoomW * leaf.RoomH);

            for (var x = 0; x < leaf.RoomW; x++)
            {
                for (var y = 0; y < leaf.RoomH; y++)
                {
                    roomTiles.Add(new Vector2i(leaf.RoomX + x, leaf.RoomY + y));
                }
            }

            var exterior = new HashSet<Vector2i>(leaf.RoomW * 2 + leaf.RoomH * 2 + 4);

            for (var x = -1; x <= leaf.RoomW; x++)
            {
                for (var y = -1; y <= leaf.RoomH; y++)
                {
                    if (x != -1 && y != -1 && x != leaf.RoomW && y != leaf.RoomH)
                        continue;

                    var tile = new Vector2i(leaf.RoomX + x, leaf.RoomY + y);

                    if (!reservedTiles.Contains(tile))
                        exterior.Add(tile);
                }
            }

            foreach (var tile in roomTiles)
            {
                setTiles.Add((tile, _tile.GetVariantTile(tileDef, random)));
            }

            var bounds = new Box2i(leaf.RoomX, leaf.RoomY, leaf.RoomX + leaf.RoomW - 1, leaf.RoomY + leaf.RoomH - 1);
            var center = new Vector2(leaf.RoomX + leaf.RoomW / 2f, leaf.RoomY + leaf.RoomH / 2f);
            leaf.Room = new DungeonRoom(roomTiles, center, bounds, exterior);
            leaf.Room.Entrances.AddRange(doors);
            dungeon.AddRoom(leaf.Room);

            await SuspendDungeon();

            if (!ValidateResume())
                return Dungeon.Empty;
        }

        foreach (var tile in layout.Corridor)
        {
            setTiles.Add((tile, _tile.GetVariantTile(tileDef, random)));
        }

        _maps.SetTiles(_gridUid, _grid, setTiles);
        dungeon.CorridorTiles.UnionWith(layout.Corridor);

        dungeon.Rebuild();
        dungeon.RefreshAllTiles();
        BuildCorridorExterior(dungeon);

        _sawmill.Debug($"Station {shape} (rotation {rotation * 90}, mirror {mirror}): {dungeon.Rooms.Count} rooms, {layout.Corridor.Count} corridor tiles");
        return dungeon;
    }

    private sealed record BspStationPlan(List<(BspNode Leaf, List<Vector2i> Doors)> Rooms, HashSet<Vector2i> Corridor);

    private static bool BspShapeContains(BspStationShape shape, float u, float v)
    {
        var au = MathF.Abs(u);
        var av = MathF.Abs(v);

        return shape switch
        {
            BspStationShape.Cross => au < 0.38f || av < 0.38f,
            BspStationShape.Ring => MathF.Max(au, av) > 0.42f,
            BspStationShape.Torus => u * u + v * v < 1.0f && u * u + v * v > 0.45f * 0.45f,
            BspStationShape.H => au > 0.45f || av < 0.3f,
            BspStationShape.L => u < -0.1f || v < -0.1f,
            BspStationShape.T => v > 0.15f || au < 0.32f,
            BspStationShape.U => au > 0.42f || v < -0.4f,
            BspStationShape.Diamond => au + av < 1.08f,
            BspStationShape.Circle => u * u + v * v < 1.05f,
            BspStationShape.Spine => av < 0.3f ||
                                     av < 0.9f && (MathF.Abs(u + 0.55f) < 0.2f || au < 0.2f || MathF.Abs(u - 0.55f) < 0.2f),
            _ => true,
        };
    }

    private BspStationPlan BspStationLayout(
        BspRoomDunGen gen,
        List<BspNode> leaves,
        HashSet<Vector2i> fullCorridor,
        int areaX,
        int areaY,
        Vector2i size,
        HashSet<Vector2i>? mask,
        BspStationShape shape,
        int rotation,
        bool mirror,
        HashSet<Vector2i> reservedTiles,
        Random random)
    {
        var halfW = size.X / 2f;
        var halfH = size.Y / 2f;
        var cx = areaX + halfW;
        var cy = areaY + halfH;

        // margin > 0 grows the shape a little (corridors may run just outside the rooms' outline).
        bool Inside(float x, float y, float margin)
        {
            // Horizon: hand-drawn outline; with a margin, corridors may run one tile outside it.
            if (mask != null)
            {
                var tile = new Vector2i((int) MathF.Floor(x), (int) MathF.Floor(y));

                if (mask.Contains(tile))
                    return true;

                if (margin <= 0f)
                    return false;

                foreach (var dir in BspCardinals)
                {
                    if (mask.Contains(tile + dir))
                        return true;
                }

                return false;
            }

            var u = (x - cx) / halfW / (1f + margin);
            var v = (y - cy) / halfH / (1f + margin);

            if (mirror)
                u = -u;

            for (var i = 0; i < rotation; i++)
            {
                (u, v) = (-v, u);
            }

            return BspShapeContains(shape, u, v);
        }

        // Rooms whose centre is inside the outline.
        var kept = new List<BspNode>();

        foreach (var leaf in leaves)
        {
            if (!Inside(leaf.RoomX + leaf.RoomW / 2f, leaf.RoomY + leaf.RoomH / 2f, 0f))
                continue;

            // Horizon: with a drawn outline most of the room has to be inside it, not just its centre.
            if (mask != null)
            {
                var inside = 0;

                for (var x = 0; x < leaf.RoomW; x++)
                {
                    for (var y = 0; y < leaf.RoomH; y++)
                    {
                        if (mask.Contains(new Vector2i(leaf.RoomX + x, leaf.RoomY + y)))
                            inside++;
                    }
                }

                if (inside * 10 < leaf.RoomW * leaf.RoomH * 7)
                    continue;
            }

            var blocked = false;

            for (var x = 0; x < leaf.RoomW && !blocked; x++)
            {
                for (var y = 0; y < leaf.RoomH; y++)
                {
                    if (reservedTiles.Contains(new Vector2i(leaf.RoomX + x, leaf.RoomY + y)))
                    {
                        blocked = true;
                        break;
                    }
                }
            }

            if (!blocked)
                kept.Add(leaf);
        }

        var corridor = new HashSet<Vector2i>();

        foreach (var tile in fullCorridor)
        {
            if (Inside(tile.X + 0.5f, tile.Y + 0.5f, 0.08f))
                corridor.Add(tile);
        }

        // Doors onto the remaining corridors; a room left without a corridor next to it is dropped.
        var rooms = new List<(BspNode Leaf, List<Vector2i> Doors)>();

        foreach (var leaf in kept)
        {
            var doors = BspCorridorDoors(leaf, corridor, random);

            if (doors.Count > 0)
                rooms.Add((leaf, doors));
        }

        // Keep only the largest walkable part (rooms joined through their doors and the corridors).
        var floor = new HashSet<Vector2i>(corridor);
        var roomOf = new Dictionary<Vector2i, int>();

        for (var i = 0; i < rooms.Count; i++)
        {
            var leaf = rooms[i].Leaf;

            for (var x = 0; x < leaf.RoomW; x++)
            {
                for (var y = 0; y < leaf.RoomH; y++)
                {
                    var tile = new Vector2i(leaf.RoomX + x, leaf.RoomY + y);
                    floor.Add(tile);
                    roomOf[tile] = i;
                }
            }

            floor.UnionWith(rooms[i].Doors);
        }

        var visited = new HashSet<Vector2i>();
        HashSet<Vector2i>? bestComponent = null;
        var bestRooms = -1;

        foreach (var start in floor)
        {
            if (visited.Contains(start))
                continue;

            var component = new HashSet<Vector2i> { start };
            var roomsInComponent = new HashSet<int>();
            var open = new Stack<Vector2i>();
            open.Push(start);
            visited.Add(start);

            while (open.Count > 0)
            {
                var current = open.Pop();

                if (roomOf.TryGetValue(current, out var roomIndex))
                    roomsInComponent.Add(roomIndex);

                foreach (var dir in BspCardinals)
                {
                    var next = current + dir;

                    if (!floor.Contains(next) || !visited.Add(next))
                        continue;

                    component.Add(next);
                    open.Push(next);
                }
            }

            if (roomsInComponent.Count > bestRooms)
            {
                bestRooms = roomsInComponent.Count;
                bestComponent = component;
            }
        }

        if (bestComponent == null)
            return new BspStationPlan(new List<(BspNode, List<Vector2i>)>(), new HashSet<Vector2i>());

        var finalRooms = rooms.FindAll(r => bestComponent.Contains(new Vector2i(r.Leaf.RoomX, r.Leaf.RoomY)));
        corridor.IntersectWith(bestComponent);

        return new BspStationPlan(finalRooms, corridor);
    }

    /// <summary>
    /// Door(s) from a room onto an adjacent corridor tile (never at a ring corner): one, sometimes a second a few tiles
    /// away so bigger rooms are not dead ends.
    /// </summary>
    private static List<Vector2i> BspCorridorDoors(BspNode leaf, HashSet<Vector2i> corridor, Random random)
    {
        var candidates = new List<Vector2i>();

        void Side(int fixedCoord, int from, int to, bool horizontalSide, int outward)
        {
            for (var i = from; i <= to; i++)
            {
                var door = horizontalSide ? new Vector2i(i, fixedCoord) : new Vector2i(fixedCoord, i);
                var beyond = horizontalSide ? new Vector2i(i, fixedCoord + outward) : new Vector2i(fixedCoord + outward, i);

                if (corridor.Contains(beyond))
                    candidates.Add(door);
            }
        }

        // Bottom, top, left, right ring tiles without the corners.
        Side(leaf.RoomY - 1, leaf.RoomX, leaf.RoomX + leaf.RoomW - 1, true, -1);
        Side(leaf.RoomY + leaf.RoomH, leaf.RoomX, leaf.RoomX + leaf.RoomW - 1, true, 1);
        Side(leaf.RoomX - 1, leaf.RoomY, leaf.RoomY + leaf.RoomH - 1, false, -1);
        Side(leaf.RoomX + leaf.RoomW, leaf.RoomY, leaf.RoomY + leaf.RoomH - 1, false, 1);

        var doors = new List<Vector2i>();

        if (candidates.Count == 0)
            return doors;

        var first = candidates[random.Next(candidates.Count)];
        doors.Add(first);

        if (candidates.Count > 8 && random.Prob(0.5f))
        {
            var far = candidates.FindAll(c => Math.Abs(c.X - first.X) + Math.Abs(c.Y - first.Y) >= 4);

            if (far.Count > 0)
                doors.Add(far[random.Next(far.Count)]);
        }

        return doors;
    }
}
