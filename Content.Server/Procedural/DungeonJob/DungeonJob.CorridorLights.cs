using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Content.Shared.Procedural;
using Content.Shared.Procedural.PostGeneration;
using Robust.Shared.Random;

namespace Content.Server.Procedural.DungeonJob;

public sealed partial class DungeonJob
{
    /// <summary>
    /// <see cref="CorridorLightsDunGen"/>
    /// </summary>
    private async Task PostGen(CorridorLightsDunGen gen, Dungeon dungeon, HashSet<Vector2i> reservedTiles, Random random)
    {
        var table = _prototype.Index(gen.Table);
        var placed = new List<Vector2i>();
        var dirs = new[] { new Vector2i(0, 1), new Vector2i(1, 0), new Vector2i(0, -1), new Vector2i(-1, 0) };

        bool IsWall(Vector2i tile)
        {
            return !dungeon.CorridorTiles.Contains(tile) &&
                   !dungeon.RoomTiles.Contains(tile) &&
                   !dungeon.Entrances.Contains(tile);
        }

        // Sorted so the result only depends on the seed.
        foreach (var tile in dungeon.CorridorTiles.OrderBy(t => t.X).ThenBy(t => t.Y))
        {
            if (reservedTiles.Contains(tile))
                continue;

            Vector2i? wallDir = null;

            foreach (var dir in dirs)
            {
                if (IsWall(tile + dir))
                {
                    wallDir = dir;
                    break;
                }
            }

            if (wallDir == null)
                continue;

            var tooClose = false;

            foreach (var other in placed)
            {
                if (Math.Max(Math.Abs(other.X - tile.X), Math.Abs(other.Y - tile.Y)) < gen.Spacing)
                {
                    tooClose = true;
                    break;
                }
            }

            if (tooClose)
                continue;

            // The spot counts as taken even when it stays dark, so darkness comes in stretches, not gaps.
            placed.Add(tile);

            if (!random.Prob(gen.Chance))
                continue;

            // Light faces away from its wall, into the corridor (same convention as wall-mounted room lights).
            var facing = -wallDir.Value;
            var coords = _maps.GridTileToLocal(_gridUid, _grid, tile);

            foreach (var proto in _entTable.GetSpawns(table, random))
            {
                if (FurnishSpawn(proto, coords) is { } uid)
                    _transform.SetLocalRotation(uid, new Vector2(facing.X, facing.Y).ToWorldAngle());
            }

            await SuspendDungeon();

            if (!ValidateResume())
                return;
        }
    }
}
