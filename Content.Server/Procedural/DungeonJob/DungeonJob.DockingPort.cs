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

        bool Occupied(Vector2i tile)
        {
            return dungeon.AllTiles.Contains(tile) || dungeon.Entrances.Contains(tile) || reservedTiles.Contains(tile);
        }

        // A spot is the middle tile of a 3-wide corridor end that touches the hull, with open space in front.
        var candidates = new List<(Vector2i Center, Vector2i Out)>();

        foreach (var tile in dungeon.CorridorTiles.OrderBy(t => t.X).ThenBy(t => t.Y))
        {
            foreach (var dir in dirs)
            {
                var side = new Vector2i(dir.Y, -dir.X);

                if (!dungeon.CorridorTiles.Contains(tile + side) || !dungeon.CorridorTiles.Contains(tile - side))
                    continue;

                var open = true;

                for (var k = 1; k <= gen.Clearance && open; k++)
                {
                    for (var s = -2; s <= 2; s++)
                    {
                        if (Occupied(tile + dir * k + side * s))
                        {
                            open = false;
                            break;
                        }
                    }
                }

                if (open)
                    candidates.Add((tile, dir));
            }
        }

        random.Shuffle(CollectionsMarshal.AsSpan(candidates));
        var count = random.Next(gen.MinCount, gen.MaxCount + 1);
        var placed = new List<Vector2i>();

        foreach (var (center, dir) in candidates)
        {
            if (placed.Count >= count)
                break;

            if (placed.Any(p => Math.Max(Math.Abs(p.X - center.X), Math.Abs(p.Y - center.Y)) < gen.Spacing))
                continue;

            placed.Add(center);
            BuildDockPair(gen, tileDef, center, dir, reservedTiles, random);
        }

        _sawmill.Debug($"Placed {placed.Count} dock pairs out of {candidates.Count} hull spots");
        await SuspendDungeon();
    }

    private void BuildDockPair(DockingPortDunGen gen, ContentTileDefinition tileDef, Vector2i center, Vector2i dir,
        HashSet<Vector2i> reservedTiles, Random random)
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
            for (var s = -2; s <= 2; s++)
            {
                var tile = center + dir * k + side * s;
                tiles.Add((tile, _tile.GetVariantTile(tileDef, random)));
                reservedTiles.Add(tile);

                var proto = Math.Abs(s) != 1 ? gen.Wall : k == 1 ? gen.Airlock : gen.Dock;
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
