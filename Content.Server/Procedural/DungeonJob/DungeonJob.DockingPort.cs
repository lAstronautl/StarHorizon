using System.Linq;
using System.Threading.Tasks;
using Content.Shared.Maps;
using Content.Shared.Procedural;
using Content.Shared.Procedural.PostGeneration;
using System.Runtime.InteropServices;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server.Procedural.DungeonJob;

public sealed partial class DungeonJob
{
    /// <summary>
    /// <see cref="DockingPortDunGen"/>
    /// </summary>
    private async Task PostGen(DockingPortDunGen gen, Dungeon dungeon, HashSet<Vector2i> reservedTiles, Random random)
    {
        var dirs = new[] { new Vector2i(0, 1), new Vector2i(1, 0), new Vector2i(0, -1), new Vector2i(-1, 0) };
        var tileDef = (ContentTileDefinition) _tileDefManager[gen.Tile];

        // The hull line itself (k == 1) is the exterior wall the dock replaces; further out any wall means
        // another part of the station is in the way.
        bool Occupied(Vector2i tile, int k)
        {
            if (dungeon.RoomTiles.Contains(tile) || dungeon.CorridorTiles.Contains(tile) ||
                dungeon.Entrances.Contains(tile) || reservedTiles.Contains(tile))
            {
                return true;
            }

            return k > 1 && (dungeon.RoomExteriorTiles.Contains(tile) || dungeon.CorridorExteriorTiles.Contains(tile));
        }

        // Free strip in front of a tile: `half` tiles to each side for the 2 tiles of the dock itself,
        // the dock's own column for the approach.
        bool Open(Vector2i tile, Vector2i dir, int half)
        {
            var side = new Vector2i(dir.Y, -dir.X);

            for (var k = 1; k <= gen.Clearance; k++)
            {
                var reach = k <= 2 ? half : Math.Min(half, 1);

                for (var s = -reach; s <= reach; s++)
                {
                    if (Occupied(tile + dir * k + side * s, k))
                        return false;
                }
            }

            return true;
        }

        // Pairs: the middle tile of a 3-wide corridor that touches the hull.
        // Singles: any corridor tile at the hull; last resort, a room tile at the hull (the dock opens the room).
        var pairs = new List<(Vector2i Center, Vector2i Out)>();
        var singles = new List<(Vector2i Center, Vector2i Out)>();
        var roomSingles = new List<(Vector2i Center, Vector2i Out)>();

        foreach (var tile in dungeon.CorridorTiles.OrderBy(t => t.X).ThenBy(t => t.Y))
        {
            foreach (var dir in dirs)
            {
                var side = new Vector2i(dir.Y, -dir.X);

                if (dungeon.CorridorTiles.Contains(tile + side) && dungeon.CorridorTiles.Contains(tile - side) && Open(tile, dir, 2))
                    pairs.Add((tile, dir));
                else if (Open(tile, dir, 1))
                    singles.Add((tile, dir));
            }
        }

        foreach (var tile in dungeon.RoomTiles.OrderBy(t => t.X).ThenBy(t => t.Y))
        {
            foreach (var dir in dirs)
            {
                var side = new Vector2i(dir.Y, -dir.X);

                // Not at a room corner, so the inner airlock sits in a straight wall.
                if (dungeon.RoomTiles.Contains(tile + side) && dungeon.RoomTiles.Contains(tile - side) && Open(tile, dir, 1))
                    roomSingles.Add((tile, dir));
            }
        }

        random.Shuffle(CollectionsMarshal.AsSpan(pairs));
        random.Shuffle(CollectionsMarshal.AsSpan(singles));
        random.Shuffle(CollectionsMarshal.AsSpan(roomSingles));
        var count = random.Next(gen.MinCount, gen.MaxCount + 1);
        var placed = new List<Vector2i>();

        bool TooClose(Vector2i center)
        {
            return placed.Any(p => Math.Max(Math.Abs(p.X - center.X), Math.Abs(p.Y - center.Y)) < gen.Spacing);
        }

        foreach (var (center, dir) in pairs)
        {
            if (placed.Count >= count)
                break;

            if (TooClose(center))
                continue;

            placed.Add(center);
            BuildDock(gen, tileDef, center, dir, true, reservedTiles, random);
        }

        // Fill up to the minimum with single docks.
        foreach (var (center, dir) in singles.Concat(roomSingles))
        {
            if (placed.Count >= gen.MinCount)
                break;

            // A room tile may already have been taken by a corridor dock through the same wall.
            if (TooClose(center) || reservedTiles.Contains(center + dir))
                continue;

            placed.Add(center);
            BuildDock(gen, tileDef, center, dir, false, reservedTiles, random);
        }

        _sawmill.Debug($"Placed {placed.Count} docks ({pairs.Count} pair spots, {singles.Count} corridor and {roomSingles.Count} room single spots)");
        await SuspendDungeon();
    }

    /// <summary>
    /// Pair: two docks at side offsets -1 and +1 split by a wall. Single: one dock in the middle.
    /// </summary>
    private void BuildDock(DockingPortDunGen gen, ContentTileDefinition tileDef, Vector2i center, Vector2i dir,
        bool pair, HashSet<Vector2i> reservedTiles, Random random)
    {
        var side = new Vector2i(dir.Y, -dir.X);

        // Docks face "local south", so turn (0, -1) into the outward direction.
        var rotation = dir.Y < 0 ? Angle.Zero
            : dir.X > 0 ? new Angle(Math.PI / 2)
            : dir.Y > 0 ? new Angle(Math.PI)
            : new Angle(-Math.PI / 2);

        var tiles = new List<(Vector2i, Tile)>();
        var layout = new List<(Vector2i Tile, EntProtoId Proto)>();

        for (var k = 1; k <= 2; k++)
        {
            var half = pair ? 2 : 1;

            for (var s = -half; s <= half; s++)
            {
                var tile = center + dir * k + side * s;
                tiles.Add((tile, _tile.GetVariantTile(tileDef, random)));
                reservedTiles.Add(tile);

                var door = pair ? Math.Abs(s) == 1 : s == 0;
                var proto = !door ? gen.Wall : k == 1 ? gen.Airlock : gen.Dock;
                layout.Add((tile, proto));
            }
        }

        // The hull wall or window that was there goes away.
        var toDelete = new List<EntityUid>();

        foreach (var (tile, _) in layout)
        {
            var anchored = _maps.GetAnchoredEntitiesEnumerator(_gridUid, _grid, tile);

            while (anchored.MoveNext(out var ent))
            {
                toDelete.Add(ent.Value);
            }
        }

        // Deleted after the scan: deleting unanchors and changes the list being enumerated.
        foreach (var ent in toDelete)
        {
            _entManager.DeleteEntity(ent);
        }

        _maps.SetTiles(_gridUid, _grid, tiles);

        foreach (var (tile, proto) in layout)
        {
            var uid = _entManager.SpawnEntity(proto, _maps.GridTileToLocal(_gridUid, _grid, tile));
            _transform.SetLocalRotation(uid, rotation);
        }
    }
}
