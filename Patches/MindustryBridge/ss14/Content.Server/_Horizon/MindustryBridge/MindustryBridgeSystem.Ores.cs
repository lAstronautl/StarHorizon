using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Mining;
using Content.Shared.Mining.Components;
using Content.Shared.Parallax.Biomes;
using Content.Shared.Parallax.Biomes.Markers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Ore on the planet. A rock holding an ore from the table (<see cref="MindustryBridgeItemsPrototype.Ores"/>) goes to
/// Mindustry with the item it gives and how much (<c>[x, y, "rock", look, item, amount]</c>): there it is a wall its
/// units mine, as Mindustry mines ore in walls. When Mindustry has taken that much it says so (<c>planet-ore-spent</c>)
/// and the rock here turns to plain rock; a rock mined here goes from there as any rock does.
/// Veins come from the biome's ore layers, which SS14 lays only as the planet loads around players; the planet square
/// is reckoned up front (<see cref="BiomeSystem.Preload"/>), so Mindustry sees every vein from the start.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    private Dictionary<ProtoId<OrePrototype>, MindustryBridgeOre> _ores = new();

    /// <summary>
    /// Each planet cell's ore as sent, <c>item:amount</c>, "" for none.
    /// </summary>
    private string[] _planetOres = Array.Empty<string>();

    /// <summary>
    /// The planet square whose ore veins were reckoned: map, origin, size.
    /// </summary>
    private (EntityUid, Vector2i, int)? _planetPreloaded;

    private void LoadOreTable(MindustryBridgeItemsPrototype table)
    {
        _ores = new Dictionary<ProtoId<OrePrototype>, MindustryBridgeOre>(table.Ores);
    }

    /// <summary>
    /// Asks the biome to work out where its ore veins lie in the planet square (without loading it). False the first
    /// time for a square: the biome does it on its next update, so the square is sent after.
    /// </summary>
    private bool PlanetVeinsReady(EntityUid map)
    {
        var square = (map, _planetOrigin, _planetSize);
        if (_planetPreloaded == square)
            return true;

        _planetPreloaded = square;
        _biome.Preload(map, Comp<BiomeComponent>(map),
            new Box2(_planetOrigin, _planetOrigin + new Vector2i(_planetSize, _planetSize)).Enlarged(1f));
        return false;
    }

    /// <summary>
    /// What the biome's ore layers will put on a tile not loaded yet, in place of the plain rock it holds.
    /// </summary>
    private string MaskedByVein(BiomeComponent biome, Vector2i tile, string proto)
    {
        var chunk = SharedMapSystem.GetChunkIndices(tile, 8) * 8;
        // Read only, as in PlanetCell.
        IReadOnlyDictionary<Vector2i, Dictionary<string, List<Vector2i>>> pending = biome.PendingMarkers;
        if (!pending.TryGetValue(chunk, out var layers))
            return proto;

        foreach (var (layer, nodes) in layers)
        {
            if (nodes.Contains(tile) && _proto.TryIndex<BiomeMarkerLayerPrototype>(layer, out var layerProto)
                && layerProto.EntityMask.TryGetValue(proto, out var masked))
                return masked;
        }

        return proto;
    }

    /// <summary>
    /// The ore a rock holds, by the rock itself if it is spawned, else by its prototype.
    /// </summary>
    private MindustryBridgeOre? OreOf(string proto, EntityUid? real)
    {
        ProtoId<OrePrototype>? ore = null;
        if (real is { } uid && TryComp(uid, out OreVeinComponent? vein))
            ore = vein.CurrentOre;
        else if (_proto.TryIndex<EntityPrototype>(proto, out var entProto)
                 && entProto.TryGetComponent(out OreVeinComponent? protoVein, EntityManager.ComponentFactory))
            ore = protoVein.CurrentOre;

        return ore is { } id && _ores.TryGetValue(id, out var entry) ? entry : null;
    }

    /// <summary>
    /// Mindustry has mined a rock's vein out: <c>planet-ore-spent {x, y}</c>. The rock turns to the plain rock the
    /// biome would have put there; one not spawned yet is struck from the biome and the plain rock put in its place.
    /// </summary>
    private void HandlePlanetOreSpent(JsonObject message)
    {
        if (!_planetSynced || _planetMap is not { } map || (int?) message["x"] is not { } x || (int?) message["y"] is not { } y
            || x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
            return;

        var tile = _planetOrigin + new Vector2i(x, y);
        var (_, proto, real, _) = PlanetCell(tile);
        if (proto == null || KindOf(proto) != Rock || OreOf(proto, real) == null)
            return;

        var plain = PlainRock(map, proto);
        EntityUid rock;
        if (real is { } uid && plain == null)
        {
            rock = uid;
        }
        else if (real is { } oreRock)
        {
            var coords = Transform(oreRock).Coordinates;
            QueueDel(oreRock);
            rock = Spawn(plain, coords);
        }
        else
        {
            _biome.ReserveTiles(map, new Box2(tile, tile + Vector2i.One).Enlarged(-0.1f), new List<(Vector2i, Tile)>());
            rock = Spawn(plain ?? proto, _map.GridTileToLocal(map, Comp<MapGridComponent>(map), tile));
        }

        // Spent: no ore left in it, here either, whatever it would have rolled.
        if (TryComp(rock, out OreVeinComponent? vein))
            vein.CurrentOre = null;

        for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
                _planetDirty.Add(tile + new Vector2i(dx, dy));
    }

    /// <summary>
    /// The plain rock an ore rock stands in for, by the biome's ore layers (WallRockTin → WallRock).
    /// </summary>
    private string? PlainRock(EntityUid map, string oreRock)
    {
        IReadOnlySet<ProtoId<BiomeMarkerLayerPrototype>> layers = Comp<BiomeComponent>(map).MarkerLayers;
        foreach (var layer in layers)
        {
            if (!_proto.TryIndex<BiomeMarkerLayerPrototype>(layer, out var layerProto))
                continue;
            foreach (var (plain, masked) in layerProto.EntityMask)
            {
                if (masked == oreRock)
                    return plain;
            }
        }

        return null;
    }

    private static string OreKey(MindustryBridgeOre? ore) => ore == null ? "" : $"{ore.Item}:{ore.Amount}";

    /// <summary>
    /// A cell as sent: <c>[x, y, kind, look]</c>, and the ore's item and amount if it has one.
    /// </summary>
    private static JsonArray CellJson(int x, int y, string kind, int look, string ore)
    {
        var cell = new JsonArray(x, y, kind, look);
        var colon = ore.LastIndexOf(':');
        if (colon > 0 && int.TryParse(ore[(colon + 1)..], out var amount))
        {
            cell.Add(ore[..colon]);
            cell.Add(amount);
        }

        return cell;
    }
}
