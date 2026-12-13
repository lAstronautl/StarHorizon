using System.Threading.Tasks;
using Content.Server._Horizon.Procedural;
using Content.Shared.Procedural;
using Content.Shared.Procedural.PostGeneration;
using Robust.Shared.Random;

namespace Content.Server.Procedural.DungeonJob;

public sealed partial class DungeonJob
{
    /// <summary>
    /// <see cref="DecayDunGen"/>
    /// </summary>
    private async Task PostGen(DecayDunGen gen, Dungeon dungeon, HashSet<Vector2i> reservedTiles, Random random)
    {
        if (!random.Prob(gen.Chance))
            return;

        var intensity = Math.Max(0.1f, gen.Intensity + (random.NextFloat() * 2f - 1f) * gen.Spread);
        var options = new GridDecayOptions
        {
            Intensity = intensity,
            Epicenters = gen.Epicenters,
            Asteroid = gen.Asteroid,
            EpicentersOnFloor = gen.EpicentersOnFloor,
            BreachWalls = gen.BreachWalls,
        };

        // Same seeded stream as the rest of the dungeon, so a seed always gives the same wreck.
        var result = _entManager.System<GridDecaySystem>().Decay(_gridUid, _grid, options, new GridDecayRandom(random));
        _sawmill.Debug($"Decayed dungeon (intensity {intensity:0.00}): {result.SpaceTiles} tiles opened to space, {result.EntitiesReplaced} entities wrecked");

        await SuspendDungeon();

        if (!ValidateResume())
            return;

        // Tiles blown out into space no longer belong to rooms/corridors: mission setup must not place
        // targets or mobs there.
        bool IsGone(Vector2i tile)
        {
            return !_maps.TryGetTileRef(_gridUid, _grid, tile, out var tileRef) || tileRef.Tile.IsEmpty;
        }

        foreach (var room in dungeon.Rooms)
        {
            room.Tiles.RemoveWhere(IsGone);
        }

        dungeon.CorridorTiles.RemoveWhere(IsGone);
        dungeon.Rebuild();
        dungeon.RefreshAllTiles();
    }
}
