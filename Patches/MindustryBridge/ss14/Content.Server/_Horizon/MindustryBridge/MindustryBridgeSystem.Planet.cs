using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Server._Horizon.Planet;
using Content.Server.Parallax;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Doors;
using Content.Shared.Doors.Components;
using Content.Shared.Doors.Systems;
using Content.Shared.Maps;
using Content.Shared.Physics;
using Content.Shared.Stacks;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Content.Shared.Parallax.Biomes;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// The SS14 planet as the Mindustry map. A square of the planet around its outpost goes to Mindustry once
/// (<c>planet</c>), then only what changes on it (<c>planet-diff</c>), every half second.
/// <list type="bullet">
/// <item>Each cell has its SS14 floor (texture and variant), and maybe a thing standing on it: <c>rock</c> (rock walls:
/// nobody in Mindustry removes them and every unit goes around), <c>water</c>, <c>tree</c> (trees and boulders: the
/// Mindustry player's drone may break them, enemy waves go around them), <c>building</c> (SS14 buildings that stop a
/// walking mob), <c>door</c> or <c>door-open</c> (an SS14 door as it stands now) or <c>deco</c> (whatever SS14 mobs walk
/// through: units walk through it too, the drone may break it).</item>
/// <item>Doors work as Mindustry doors: shut, they stop every unit and enemies have to break them; NanoTrasen's side asks
/// them open (<c>planet-door</c>) and the real door here opens if it can.</item>
/// <item>Each thing comes with the SS14 layers to draw it (<see cref="RiftVisualsSystem"/>), rock edges included.</item>
/// <item>SS14 buildings stand on the players' team (Sharded): enemy waves shoot them, the hits come back
/// (<c>planet-damage</c>) and damage the building here with its own armour; when it breaks here it goes there.</item>
/// <item>A drone breaking a tree or a building there (<c>planet-break</c>) destroys it here.</item>
/// </list>
/// The planet is infinite and is spawned only around players. Tiles not spawned yet are read from the biome generator,
/// exactly as SS14 will spawn them; so the whole square is there from the start.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly PlanetSystem _planets = default!;
    [Dependency] private readonly BiomeSystem _biome = default!;
    [Dependency] private readonly SharedDoorSystem _doors = default!;

    private const float PlanetInterval = 0.5f;
    private const string Rock = "rock", Tree = "tree", Water = "water", Deco = "deco", Building = "building", Door = "door", DoorOpen = "door-open", StorageKind = "storage";

    private bool _planetSynced;
    private float _planetAccumulator;
    private EntityUid? _planetMap;
    private Vector2i _planetOrigin;
    private int _planetSize;
    private readonly List<EntityUid> _planetGrids = new();

    private readonly List<(string Key, int Variant)> _planetFloorKeys = new();
    private readonly Dictionary<(string, int), int> _planetFloorIndex = new();
    private readonly List<JsonArray> _planetLooks = new();
    private readonly Dictionary<string, int> _planetLookIndex = new();
    private int[] _planetFloors = Array.Empty<int>();
    private string[] _planetKinds = Array.Empty<string>();
    private int[] _planetLookOf = Array.Empty<int>();
    private readonly HashSet<Vector2i> _planetDirty = new();

    private readonly Dictionary<string, string?> _kindOfPrototype = new();

    private void InitializePlanet()
    {
        SubscribeLocalEvent<AnchorStateChangedEvent>(OnPlanetAnchor);
        SubscribeLocalEvent<TileChangedEvent>(OnPlanetTileChanged);
        SubscribeLocalEvent<DoorComponent, DoorStateChangedEvent>(OnPlanetDoorChanged);
    }

    private void OnPlanetDoorChanged(EntityUid uid, DoorComponent door, DoorStateChangedEvent args)
    {
        if (!_planetSynced || Transform(uid).GridUid is not { } grid)
            return;
        MarkDirty(grid, _transform.GetWorldPosition(uid));
    }

    /// <summary>
    /// The planet square as sent: size, and the planet tile of its south-west corner. Null before it is sent.
    /// </summary>
    public (EntityUid Map, Vector2i Origin, int Size)? PlanetLink => _planetSynced && _planetMap is { } map ? (map, _planetOrigin, _planetSize) : null;

    #region Watching for changes

    private void MarkDirty(EntityUid grid, Vector2 worldPos)
    {
        if (!_planetSynced || _planetMap is not { } map || Transform(grid).MapUid != map)
            return;

        var tile = new Vector2i((int) MathF.Floor(worldPos.X), (int) MathF.Floor(worldPos.Y));
        // Neighbours too: their smoothing and rock edges depend on this tile.
        for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
                _planetDirty.Add(tile + new Vector2i(dx, dy));
    }

    private void OnPlanetAnchor(ref AnchorStateChangedEvent ev)
    {
        if (!_planetSynced || ev.Transform.GridUid is not { } grid)
            return;
        MarkDirty(grid, _transform.GetWorldPosition(ev.Transform));
    }

    private void OnPlanetTileChanged(ref TileChangedEvent ev)
    {
        if (!_planetSynced)
            return;
        var grid = ev.Entity;
        foreach (var change in ev.Changes)
        {
            var world = Vector2.Transform(_map.GridTileToLocal(grid, grid.Comp, change.GridIndices).Position,
                _transform.GetWorldMatrix(grid));
            MarkDirty(grid, world);
        }
    }

    #endregion

    private void UpdatePlanet(float frameTime)
    {
        _planetAccumulator += frameTime;
        if (_planetAccumulator < PlanetInterval)
            return;
        _planetAccumulator = 0f;

        if (!Connected || _conn == null)
            return;

        if (!_planetSynced)
        {
            SendPlanet();
            return;
        }

        if (_planetMap is not { } map || TerminatingOrDeleted(map))
        {
            _planetSynced = false;
            return;
        }

        FlushPlanetDiff();
        FlushPlanetHealth();
        SendPlanetMachines();
        UpdateMindustryDoors();
        SendPlanetLoose();
        SendPlanetStores();
    }

    private bool FindPlanet()
    {
        _planetMap = null;
        _planetGrids.Clear();
        if (!_cfg.GetCVar(MindustryBridgeCVars.PlanetLink)
            || !_planets.LoadedPlanets.TryGetValue(_cfg.GetCVar(MindustryBridgeCVars.Planet), out var map)
            || TerminatingOrDeleted(map) || !HasComp<BiomeComponent>(map) || !HasComp<MapGridComponent>(map))
            return false;

        _planetMap = map;
        _planetSize = Math.Clamp(_cfg.GetCVar(MindustryBridgeCVars.PlanetSize), 32, 500);

        // The outpost and anything else standing on the planet: grids of their own on its map.
        Box2? outpost = null;
        var grids = EntityQueryEnumerator<MapGridComponent, TransformComponent>();
        while (grids.MoveNext(out var uid, out _, out var xform))
        {
            if (uid == map || xform.MapUid != map)
                continue;
            _planetGrids.Add(uid);
            var aabb = _transform.GetWorldMatrix(uid) is var m ? Comp<MapGridComponent>(uid).LocalAABB : default;
            var world = new Box2(Vector2.Transform(aabb.BottomLeft, m), Vector2.Transform(aabb.TopRight, m));
            if (outpost == null || world.Width * world.Height > outpost.Value.Width * outpost.Value.Height)
                outpost = world;
        }

        var center = outpost?.Center ?? Vector2.Zero;
        _planetOrigin = new Vector2i((int) MathF.Floor(center.X) - _planetSize / 2, (int) MathF.Floor(center.Y) - _planetSize / 2);
        return true;
    }

    #region Reading the planet

    /// <summary>
    /// What a thing is to Mindustry, by prototype: rock, water, tree (anything else standing there), or null if
    /// it doesn't count (markers, things under the floor, nothing to draw).
    /// </summary>
    private string? KindOf(string protoId)
    {
        if (_kindOfPrototype.TryGetValue(protoId, out var cached))
            return cached;

        var comps = PrototypeYaml.Components(_proto, protoId);
        string? kind;
        if (protoId.StartsWith("FloorWater") || protoId.StartsWith("FloorLava") || protoId.StartsWith("FloorChasm"))
            kind = Water;
        else if (comps.ContainsKey("Marker") || comps.ContainsKey("SubFloorHide") || !comps.ContainsKey("Sprite"))
            kind = null;
        else if (comps.ContainsKey("Gatherable") && comps.ContainsKey("IconSmooth"))
            kind = Rock;
        else if (protoId.StartsWith("Flora") || comps.ContainsKey("SpriteFade"))
            kind = BlocksMobs(comps) ? Tree : Deco; // the planet's own trees, bushes and boulders
        else if (comps.ContainsKey("MindustryPowerLink"))
            kind = PowerKind;                       // a power link: a battery of Mindustry's grid there
        else if (comps.ContainsKey("MindustryLiquidLink") || comps.ContainsKey("MindustryGasLink"))
            kind = LiquidKind;                      // a liquid link: a tank of Mindustry's conduits there
        else if (comps.ContainsKey("Door"))
            kind = Door;                            // a Sharded door: shut to enemies, opens for its own side
        else if (BlocksMobs(comps))
            kind = comps.ContainsKey("EntityStorage")
                ? StorageKind                       // a locker or crate: a storage for Mindustry's logistics
                : comps.ContainsKey("MaterialStorage")
                    ? MachineKind                   // a lathe or the like: Mindustry's belts feed it
                    : Building;                     // a Sharded building enemies shoot down
        else
            kind = Deco;                            // lights, chairs...: walked through in SS14, walked through here

        _kindOfPrototype[protoId] = kind;
        return kind;
    }

    private static int Rank(string? kind) => kind switch { Water => 6, Rock => 5, Building or StorageKind or MachineKind or PowerKind or LiquidKind => 4, Door => 3, Tree => 2, Deco => 1, _ => 0 };

    private const int MobMask = (int) (CollisionGroup.Impassable | CollisionGroup.MidImpassable
                                       | CollisionGroup.HighImpassable | CollisionGroup.LowImpassable);

    /// <summary>
    /// Whether a prototype's YAML fixtures stop a walking mob: a hard fixture on a layer mobs collide with.
    /// </summary>
    private static bool BlocksMobs(Dictionary<string, MappingDataNode> comps)
    {
        if (!comps.TryGetValue("Fixtures", out var fixturesComp) || !fixturesComp.TryGet("fixtures", out MappingDataNode? fixtures))
            return false;

        foreach (var (_, node) in fixtures)
        {
            if (node is not MappingDataNode fixture)
                continue;
            if (fixture.TryGet("hard", out ValueDataNode? hard) && hard.Value.Equals("false", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!fixture.TryGet("layer", out SequenceDataNode? layers))
                continue;

            var layer = 0;
            foreach (var l in layers.OfType<ValueDataNode>())
            {
                if (Enum.TryParse<CollisionGroup>(l.Value, out var group))
                    layer |= (int) group;
            }

            if ((layer & MobMask) != 0)
                return true;
        }

        return false;
    }

    private bool IsOurs(EntityUid uid) =>
        HasComp<MindustryRiftProxyComponent>(uid) || HasComp<Components.MindustryRiftComponent>(uid);

    /// <summary>
    /// The floor of a planet tile and the thing that counts most on it: a real entity if one is spawned there,
    /// else what the biome will spawn there.
    /// </summary>
    private (Tile? Floor, string? Proto, EntityUid? Real, List<(string Proto, EntityUid? Real)> All) PlanetCell(Vector2i tile)
    {
        var all = new List<(string Proto, EntityUid? Real)>();
        var map = _planetMap!.Value;
        var mapGrid = Comp<MapGridComponent>(map);
        var center = new Vector2(tile.X + 0.5f, tile.Y + 0.5f);

        (string? Proto, EntityUid? Real, int Rank) best = (null, null, 0);
        void Consider(EntityUid gridUid, MapGridComponent grid, Vector2i indices)
        {
            var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, indices);
            while (anchored.MoveNext(out var ent))
            {
                if (IsOurs(ent.Value) || MetaData(ent.Value).EntityPrototype is not { } proto)
                    continue;
                var rank = Rank(KindOf(proto.ID));
                if (rank > 0)
                    all.Add((proto.ID, ent.Value));
                if (rank > best.Rank)
                    best = (proto.ID, ent.Value, rank);
            }
        }

        // The outpost and other grids on the planet cover the planet's own tiles.
        foreach (var gridUid in _planetGrids)
        {
            if (TerminatingOrDeleted(gridUid) || !TryComp(gridUid, out MapGridComponent? grid))
                continue;
            var local = Vector2.Transform(center, _transform.GetInvWorldMatrix(gridUid));
            var indices = new Vector2i((int) MathF.Floor(local.X / grid.TileSize), (int) MathF.Floor(local.Y / grid.TileSize));
            if (!_map.TryGetTileRef(gridUid, grid, indices, out var tileRef) || tileRef.Tile.IsEmpty)
                continue;
            Consider(gridUid, grid, indices);
            return (tileRef.Tile, best.Proto, best.Real, all);
        }

        _biome.TryGetBiomeTile(map, mapGrid, tile, out var floor);
        Consider(map, mapGrid, tile);
        if (best.Real != null)
            return (floor, best.Proto, best.Real, all);

        // Not spawned yet: what the biome puts there, unless that tile was changed before.
        var biome = Comp<BiomeComponent>(map);
        var chunk = SharedMapSystem.GetChunkIndices(tile, 8) * 8;
        // Read only: BiomeComponent's access rules don't let other systems call into its collections.
        IReadOnlySet<Vector2i> loaded = biome.LoadedChunks;
        IReadOnlyDictionary<Vector2i, HashSet<Vector2i>> modifiedTiles = biome.ModifiedTiles;
        if (!loaded.Contains(chunk)
            && !(modifiedTiles.TryGetValue(chunk, out var modified) && modified.Contains(tile))
            && _biome.TryGetEntity(tile, biome, (map, mapGrid), out var spawned)
            && MaskedByVein(biome, tile, spawned) is var masked && KindOf(masked) != null)
            return (floor, masked, null, new() { (masked, null) });

        return (floor, null, null, all);
    }

    private (int Floor, string Kind, int Look, string Ore) Describe(Vector2i tile, Func<Vector2i, IReadOnlyList<string>> protosAt)
    {
        var (floor, proto, cellReal, all) = PlanetCell(tile);

        var floorIndex = -1;
        if (floor is { } f && !f.IsEmpty && _tileDefs[f.TypeId] is ContentTileDefinition { Sprite: { } sprite })
        {
            var key = "ss14:tex:" + sprite;
            if (EnsureSpriteSent(key))
            {
                if (!_planetFloorIndex.TryGetValue((key, f.Variant), out floorIndex))
                {
                    floorIndex = _planetFloorKeys.Count;
                    _planetFloorKeys.Add((key, f.Variant));
                    _planetFloorIndex[(key, f.Variant)] = floorIndex;
                }
            }
        }

        if (proto == null || KindOf(proto) is not { } kind)
            return (floorIndex, "", -1, "");
        var ore = kind == Rock ? OreKey(OreOf(proto, cellReal)) : "";
        // An open door: Mindustry units walk through it.
        if (kind == Door && cellReal is { } doorUid && TryComp(doorUid, out DoorComponent? doorComp) && doorComp.State == DoorState.Open)
            kind = DoorOpen;

        // Everything on the tile, lowest draw depth first, as SS14 draws it: a grille under its window.
        var layers = new List<RiftLayer>();
        foreach (var (thing, real) in all.OrderBy(t => _visuals.DrawDepth(t.Proto)))
        {
            // A neighbour joins if anything on its tile has a smoothing key this thing joins with.
            string? KeyAt(int dx, int dy)
            {
                string? any = null;
                foreach (var other in protosAt(tile + new Vector2i(dx, dy)))
                {
                    if (_visuals.SmoothKey(other) is not { } key)
                        continue;
                    if (_visuals.JoinsKey(thing, key))
                        return key;
                    any ??= key;
                }

                return any;
            }

            var own = real is { } uid
                ? _visuals.Layers(uid, KeyAt)
                : _visuals.PrototypeLayers(thing, KeyAt, HashCode.Combine(tile.X, tile.Y));
            if (own != null)
                layers.AddRange(own);
        }

        var look = -1;
        if (layers.Count > 0)
        {
            var json = LayersJson(layers.Take(MaxPlanetLayers).ToList());
            if (json.Count > 0)
            {
                var text = json.ToJsonString();
                if (!_planetLookIndex.TryGetValue(text, out look))
                {
                    look = _planetLooks.Count;
                    _planetLooks.Add(json);
                    _planetLookIndex[text] = look;
                }
            }
        }

        return (floorIndex, kind, look, ore);
    }

    /// <summary>
    /// Most layers drawn on one planet tile (all its things together).
    /// </summary>
    private const int MaxPlanetLayers = 16;

    #endregion

    #region Sending

    private void SendPlanet()
    {
        ClearPlanetProxies();
        ClearUnitMirrors();
        if (!FindPlanet() || _conn == null || !PlanetVeinsReady(_planetMap!.Value))
            return;

        var size = _planetSize;
        _planetFloorKeys.Clear();
        _planetFloorIndex.Clear();
        _planetLooks.Clear();
        _planetLookIndex.Clear();
        _planetFloors = new int[size * size];
        _planetKinds = new string[size * size];
        _planetLookOf = new int[size * size];
        _planetOres = new string[size * size];
        _planetDirty.Clear();

        // What stands on every tile, one tile beyond the square too, so smoothing at its edge sees its neighbours.
        var protos = new IReadOnlyList<string>[(size + 2) * (size + 2)];
        for (var y = -1; y <= size; y++)
            for (var x = -1; x <= size; x++)
                protos[(y + 1) * (size + 2) + x + 1] = PlanetCell(_planetOrigin + new Vector2i(x, y)).All.Select(a => a.Proto).ToList();
        IReadOnlyList<string> ProtoAt(Vector2i t)
        {
            var x = t.X - _planetOrigin.X + 1;
            var y = t.Y - _planetOrigin.Y + 1;
            return x < 0 || y < 0 || x >= size + 2 || y >= size + 2 ? Array.Empty<string>() : protos[y * (size + 2) + x];
        }

        var floors = new JsonArray();
        var cells = new JsonArray();
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var (floor, kind, look, ore) = Describe(_planetOrigin + new Vector2i(x, y), ProtoAt);
                var i = y * size + x;
                _planetFloors[i] = floor;
                _planetKinds[i] = kind;
                _planetLookOf[i] = look;
                _planetOres[i] = ore;
                floors.Add(floor);
                if (kind != "" || look >= 0)
                    cells.Add(CellJson(x, y, kind, look, ore));
            }
        }

        var floorKeys = new JsonArray();
        foreach (var (key, variant) in _planetFloorKeys)
            floorKeys.Add(new JsonArray(key, variant));
        var looks = new JsonArray();
        foreach (var look in _planetLooks)
            looks.Add(look.DeepClone());

        _conn.Send(new JsonObject
        {
            ["type"] = "planet", ["w"] = size, ["h"] = size,
            ["floorKeys"] = floorKeys, ["looks"] = looks, ["floors"] = floors, ["cells"] = cells,
            // The Mindustry items that can land on the planet's ground here (see HandlePlanetDrop).
            ["items"] = new JsonArray(_toStack.Keys.Select(k => (JsonNode) k).ToArray()),
            // The Mindustry liquids a liquid link takes (see HandlePlanetLiquids).
            ["liquids"] = new JsonArray(LinkLiquids.Select(k => (JsonNode) k).ToArray()),
        });
        _planetSynced = true;
        MarkPlanetHealthAll();
        _lastPlanetLoose = null;
        _lastPlanetStores = null;
        _lastPlanetMachines = null;
        Log.Info($"Sent the planet to Mindustry: {size}x{size} from {_planetOrigin}, {cells.Count} things on it");
    }

    private void FlushPlanetDiff()
    {
        if (_planetDirty.Count == 0 || _conn == null)
            return;

        var size = _planetSize;
        var dirty = _planetDirty.ToList();
        _planetDirty.Clear();

        var protoCache = new Dictionary<Vector2i, IReadOnlyList<string>>();
        IReadOnlyList<string> ProtoAt(Vector2i t)
        {
            if (!protoCache.TryGetValue(t, out var p))
                protoCache[t] = p = PlanetCell(t).All.Select(a => a.Proto).ToList();
            return p;
        }

        var floorKeysBefore = _planetFloorKeys.Count;
        var looksBefore = _planetLooks.Count;
        var floors = new JsonArray();
        var cells = new JsonArray();
        foreach (var tile in dirty)
        {
            var x = tile.X - _planetOrigin.X;
            var y = tile.Y - _planetOrigin.Y;
            if (x < 0 || y < 0 || x >= size || y >= size)
                continue;

            var (floor, kind, look, ore) = Describe(tile, ProtoAt);
            var i = y * size + x;
            if (floor != _planetFloors[i])
            {
                _planetFloors[i] = floor;
                floors.Add(new JsonArray(x, y, floor));
            }

            if (kind != _planetKinds[i] || look != _planetLookOf[i] || ore != _planetOres[i])
            {
                _planetKinds[i] = kind;
                _planetLookOf[i] = look;
                _planetOres[i] = ore;
                cells.Add(CellJson(x, y, kind, look, ore));
            }
        }

        if (floors.Count == 0 && cells.Count == 0)
            return;

        var message = new JsonObject { ["type"] = "planet-diff", ["floors"] = floors, ["cells"] = cells };
        if (_planetFloorKeys.Count > floorKeysBefore)
        {
            var added = new JsonArray();
            foreach (var (key, variant) in _planetFloorKeys.Skip(floorKeysBefore))
                added.Add(new JsonArray(key, variant));
            message["floorKeys"] = added;
        }

        if (_planetLooks.Count > looksBefore)
        {
            var added = new JsonArray();
            foreach (var look in _planetLooks.Skip(looksBefore))
                added.Add(look.DeepClone());
            message["looks"] = added;
        }

        _conn.Send(message);
    }

    /// <summary>
    /// Mindustry put things down on the planet: <c>planet-drop {drops: [[x, y, item, amount]]}</c>, x and y in
    /// Mindustry tiles. A drone dropped its load, or a belt ran out onto open ground. Each lands here as the SS14
    /// thing it stands for: a parcel as the very thing in it, an item as its stack.
    /// </summary>
    private void HandlePlanetDrop(JsonObject message)
    {
        if (!_planetSynced || _planetMap is not { } map || message["drops"] is not JsonArray drops)
            return;

        foreach (var node in drops.Take(1000))
        {
            if (node is not JsonArray d || d.Count < 4 || (float?) d[0] is not { } x || (float?) d[1] is not { } y
                || (string?) d[2] is not { } item || (int?) d[3] is not { } amount || amount is <= 0 or > 10000
                || !float.IsFinite(x) || !float.IsFinite(y) || x < -0.5f || y < -0.5f || x > _planetSize || y > _planetSize)
                continue;

            var tile = _planetOrigin + new Vector2i((int) MathF.Round(x), (int) MathF.Round(y));
            if (PlanetAnchor(tile) is not { } anchor)
                continue;
            var local = _map.GridTileToLocal(anchor.Grid, anchor.Comp, anchor.Indices)
                .Offset(new Vector2(x - MathF.Round(x), y - MathF.Round(y)));

            if (ParcelSlot(item) is { } slot)
                ReleaseParcel(slot, local, null);
            else if (_toStack.TryGetValue(item, out var stackType) && _proto.TryIndex<StackPrototype>(stackType, out var stackProto))
                _stack.SpawnMultiple(stackProto.Spawn, amount, local);
        }
    }

    /// <summary>
    /// Most loose things on the planet sent to Mindustry.
    /// </summary>
    public const int MaxPlanetLoose = 300;

    private string? _lastPlanetLoose;

    /// <summary>
    /// The things lying loose on the planet square: <c>planet-loose {items: [[id, x, y, layers]]}</c>, x and y in
    /// Mindustry tiles (a tile's centre is its whole number). Sent when it changes; Mindustry players see them with
    /// their SS14 sprites and drones pick them up (<c>pick</c> with <c>where: planet</c>).
    /// </summary>
    private void SendPlanetLoose()
    {
        if (_conn == null || PlanetLink is not { } link)
            return;

        var items = new JsonArray();
        var query = EntityQueryEnumerator<Content.Shared.Item.ItemComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform) && items.Count < MaxPlanetLoose)
        {
            if (xform.MapUid != link.Map || xform.Anchored || xform.GridUid is not { } grid || xform.ParentUid != grid)
                continue;

            var pos = _transform.GetWorldPosition(xform) - (Vector2) link.Origin;
            if (pos.X < 0 || pos.Y < 0 || pos.X >= link.Size || pos.Y >= link.Size || _visuals.Layers(uid) is not { } layers)
                continue;

            var json = LayersJson(layers);
            if (json.Count == 0)
                continue;
            items.Add(new JsonArray(GetNetEntity(uid).Id.ToString(), MathF.Round(pos.X - 0.5f, 2), MathF.Round(pos.Y - 0.5f, 2), json));
        }

        var message = new JsonObject { ["type"] = "planet-loose", ["items"] = items };
        var text = message.ToJsonString();
        if (text == _lastPlanetLoose)
            return;
        _lastPlanetLoose = text;
        _conn.Send(message);
    }

    #endregion

    /// <summary>
    /// A Mindustry drone broke a tree or a building on the planet: it goes here too. One not spawned yet is
    /// struck from the biome, so it never appears.
    /// </summary>
    private void HandlePlanetBreak(JsonObject message)
    {
        if (!_planetSynced || _planetMap is not { } map || (int?) message["x"] is not { } x || (int?) message["y"] is not { } y
            || x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
            return;

        var tile = _planetOrigin + new Vector2i(x, y);
        var (_, proto, real, all) = PlanetCell(tile);
        if (proto == null || KindOf(proto) is not (Tree or Deco or Building or StorageKind or MachineKind or PowerKind or LiquidKind or Door))
            return;

        // Built over by a drone: everything on the tile just goes (a window's grille too), so its building fits.
        // Broken by a drone: the thing breaks as it would here (a wall leaves a girder).
        var replaced = (bool?) message["replace"] == true;
        if (replaced)
        {
            foreach (var (_, thing) in all)
            {
                if (thing is { } uid && !TerminatingOrDeleted(uid))
                    QueueDel(uid);
            }
        }
        else if (real is { } broken)
            _destructible.DestroyEntity(broken);
        else
            _biome.ReserveTiles(map, new Box2(tile, tile + Vector2i.One).Enlarged(-0.1f), new List<(Vector2i, Tile)>());

        for (var dx = -1; dx <= 1; dx++)
            for (var dy = -1; dy <= 1; dy++)
                _planetDirty.Add(tile + new Vector2i(dx, dy));
    }

    /// <summary>
    /// Mindustry wants a door on the planet open or closed (a unit of NanoTrasen's side came up to it, or a player
    /// tapped it): <c>planet-door {x, y, open}</c>. The real door opens or closes as it would for anyone without a hand
    /// on it: a bolted, welded or unpowered one stays as it is. Its new state goes back as the cell's kind.
    /// </summary>
    private void HandlePlanetDoor(JsonObject message)
    {
        if (!_planetSynced || (int?) message["x"] is not { } x || (int?) message["y"] is not { } y || (bool?) message["open"] is not { } open
            || x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
            return;

        var (_, proto, real, _) = PlanetCell(_planetOrigin + new Vector2i(x, y));
        if (real is not { } uid || proto == null || KindOf(proto) != Door || !TryComp(uid, out DoorComponent? door))
            return;

        if (open)
            _doors.TryOpen(uid, door);
        else
            _doors.TryClose(uid, door);
    }

    /// <summary>
    /// Enemy fire on SS14 buildings on the planet map: <c>[x, y, kind, amount]</c>, cells of the square. Each hit
    /// damages the building here, as a shot of that kind would (see <see cref="FromMindustryDamage"/>).
    /// </summary>
    private void HandlePlanetDamage(JsonObject message)
    {
        if (!_planetSynced || message["hits"] is not JsonArray hits)
            return;

        var scale = DamageScale;
        foreach (var node in hits)
        {
            if (node is not JsonArray h || h.Count < 4 || (int?) h[0] is not { } x || (int?) h[1] is not { } y
                || (string?) h[2] is not { } kind || (float?) h[3] is not { } amount
                || !float.IsFinite(amount) || amount <= 0f || amount > 100000f
                || x < 0 || y < 0 || x >= _planetSize || y >= _planetSize
                || !FromMindustryDamage.TryGetValue(kind, out var shares))
                continue;

            var (_, proto, real, _) = PlanetCell(_planetOrigin + new Vector2i(x, y));
            if (real is not { } target || proto == null || KindOf(proto) is not (Building or StorageKind or MachineKind or PowerKind or LiquidKind or Door))
                continue;

            var damage = new Content.Shared.Damage.DamageSpecifier();
            foreach (var (type, share) in shares)
                damage.DamageDict[type] = Content.Shared.FixedPoint.FixedPoint2.New(amount * share * scale);
            _damageable.TryChangeDamage(target, damage);
        }
    }

    #region Mindustry buildings on the planet

    /// <summary>
    /// Stand-ins for the Mindustry players' buildings on the planet, by planet tile: solid, drawn with Mindustry's
    /// sprites (the rift's proxies), so SS14 sees them and nobody builds over them.
    /// </summary>
    private readonly Dictionary<Vector2i, EntityUid> _planetProxies = new();

    public IReadOnlyDictionary<Vector2i, EntityUid> PlanetProxies => _planetProxies;

    /// <summary>
    /// Each planet stand-in's Mindustry building tile (in the square), for multi-tile blocks too.
    /// </summary>
    private readonly Dictionary<EntityUid, Vector2i> _planetProxyOrigin = new();

    private void ClearPlanetProxies()
    {
        foreach (var proxy in _planetProxies.Values)
        {
            if (!TerminatingOrDeleted(proxy))
                QueueDel(proxy);
        }

        _planetProxies.Clear();
        _planetProxyOrigin.Clear();
    }

    /// <summary>
    /// The grid and tile a planet tile is on: the outpost's (or another grid's) where it covers the planet, else the
    /// planet's own, whose tile is laid first if it isn't spawned yet.
    /// </summary>
    private (EntityUid Grid, MapGridComponent Comp, Vector2i Indices)? PlanetAnchor(Vector2i tile)
    {
        var map = _planetMap!.Value;
        var center = new Vector2(tile.X + 0.5f, tile.Y + 0.5f);
        foreach (var gridUid in _planetGrids)
        {
            if (TerminatingOrDeleted(gridUid) || !TryComp(gridUid, out MapGridComponent? grid))
                continue;
            var local = Vector2.Transform(center, _transform.GetInvWorldMatrix(gridUid));
            var indices = new Vector2i((int) MathF.Floor(local.X / grid.TileSize), (int) MathF.Floor(local.Y / grid.TileSize));
            if (_map.TryGetTileRef(gridUid, grid, indices, out var tileRef) && !tileRef.Tile.IsEmpty)
                return (gridUid, grid, indices);
        }

        var mapGrid = Comp<MapGridComponent>(map);
        if (!_map.TryGetTileRef(map, mapGrid, tile, out var own) || own.Tile.IsEmpty)
            _biome.ReserveTiles(map, new Box2(tile, tile + Vector2i.One).Enlarged(-0.1f), new List<(Vector2i, Tile)>());
        if (!_map.TryGetTileRef(map, mapGrid, tile, out own) || own.Tile.IsEmpty)
            return null;
        return (map, mapGrid, tile);
    }

    /// <summary>
    /// The Mindustry players' buildings on the planet: <c>[x, y, kind, rot, size, layers]</c>, x and y the
    /// building's own tile in the square. Each covered tile gets a stand-in; one SS14 holds keeps its own thing.
    /// </summary>
    private void HandlePlanetBuilds(JsonObject message)
    {
        if (!_planetSynced || _planetMap == null || message["builds"] is not JsonArray builds)
            return;

        var wanted = new Dictionary<Vector2i, (string Kind, List<string> Keys, List<string> Files, float Rotation, int Size, Vector2i Origin)>();
        _mindustryDoors.Clear();
        foreach (var node in builds)
        {
            if (node is not JsonArray b || b.Count < 6 || (int?) b[0] is not { } x || (int?) b[1] is not { } y
                || (string?) b[2] is not { } kind || (float?) b[3] is not { } rotation || (int?) b[4] is not { } size
                || size is < 1 or > 6 || b[5] is not JsonArray layers || wanted.Count > 20000)
                continue;

            var keys = new List<string>();
            var files = new List<string>();
            foreach (var l in layers)
            {
                if (l is JsonArray layer && layer.Count >= 2 && (string?) layer[0] is { } key && (string?) layer[1] is { } file
                    && keys.Count < MaxProxyLayers)
                {
                    keys.Add(key);
                    files.Add(file);
                    RequestMindustrySprite(key);
                }
            }

            if (keys.Count == 0)
                continue;

            if (kind is MindustryDoorShut or MindustryDoorOpen)
                _mindustryDoors[new Vector2i(x, y)] = kind == MindustryDoorOpen;

            var offset = -(size - 1) / 2;
            for (var dx = 0; dx < size; dx++)
            {
                for (var dy = 0; dy < size; dy++)
                {
                    var cx = x + offset + dx;
                    var cy = y + offset + dy;
                    if (cx < 0 || cy < 0 || cx >= _planetSize || cy >= _planetSize)
                        continue;
                    var main = cx == x && cy == y;
                    wanted[_planetOrigin + new Vector2i(cx, cy)] = (main ? kind : "part", keys, files, rotation, size, new Vector2i(x, y));
                }
            }
        }

        foreach (var (tile, proxy) in _planetProxies.ToArray())
        {
            if (!TerminatingOrDeleted(proxy) && wanted.TryGetValue(tile, out var want)
                && TryComp<MindustryRiftProxyComponent>(proxy, out var comp)
                && comp.Kind == want.Kind && comp.LayerKeys.SequenceEqual(want.Keys) && MathHelper.CloseTo(comp.Rotation, want.Rotation)
                && _planetProxyOrigin.TryGetValue(proxy, out var had) && had == want.Origin
                && MetaData(proxy).EntityPrototype?.ID == PlanetProxyPrototype(want.Kind, want.Origin))
                continue;

            if (!TerminatingOrDeleted(proxy))
                QueueDel(proxy);
            _planetProxies.Remove(tile);
            _planetProxyOrigin.Remove(proxy);
        }

        foreach (var (tile, want) in wanted)
        {
            // A tile an SS14 thing holds keeps it (it was built after the Mindustry building, or the replace is
            // still on its way); markers and things under the floor don't count.
            if (_planetProxies.ContainsKey(tile) || PlanetCell(tile).Real != null || PlanetAnchor(tile) is not { } anchor)
                continue;

            var conveyor = want.Kind == "conveyor";
            var proxy = Spawn(PlanetProxyPrototype(want.Kind, want.Origin),
                _map.GridTileToLocal(anchor.Grid, anchor.Comp, anchor.Indices));
            _transform.SetLocalRotation(proxy, conveyor ? FromMindustryRotation((int) MathF.Round(want.Rotation / 90f)) : Angle.Zero);

            _planetProxyOrigin[proxy] = want.Origin;
            var comp = EnsureComp<MindustryRiftProxyComponent>(proxy);
            comp.Kind = want.Kind;
            comp.Key = want.Keys[0];
            comp.File = want.Files[0];
            comp.LayerKeys = want.Keys;
            comp.LayerFiles = want.Files;
            comp.Rotation = want.Rotation;
            comp.Size = want.Size;
            Dirty(proxy, comp);
            _planetProxies[tile] = proxy;
        }
    }

    #endregion
}
