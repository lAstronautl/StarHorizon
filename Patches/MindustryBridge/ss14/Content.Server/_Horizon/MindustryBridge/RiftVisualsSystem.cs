using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Content.Shared.Clothing.Components;
using Content.Shared.Doors.Components;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Humanoid.Prototypes;
using Content.Shared.Inventory;
using Content.Shared.Light;
using Content.Shared.Sprite;
using Content.Shared.Power;
using Content.Shared.Tools.Components;
using Content.Shared.Wires;
using Robust.Shared.ContentPack;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Reflection;
using Robust.Shared.Serialization.Markdown.Mapping;
using Robust.Shared.Serialization.Markdown.Sequence;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Utility;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// One sprite layer of an SS14 entity as the other side of the rift should draw it.
/// <paramref name="Dir"/> is a fixed RSI direction (0 S, 1 N, 2 E, 3 W) or -1 to follow the entity's rotation;
/// <paramref name="Color"/> is a tint as <c>#rrggbbaa</c>, or null.
/// </summary>
public readonly record struct RiftLayer(string Rsi, string State, int Dir = -1, string? Color = null, float OffsetX = 0, float OffsetY = 0);

/// <summary>
/// Works out on the server what the SS14 client would draw for an entity, so Mindustry shows the same thing:
/// the prototype's sprite layers, changed by its appearance data the way the YAML <c>GenericVisualizer</c>, doors and
/// lights do, and walls and windows joined to their neighbours the way <c>IconSmoothSystem</c> does. The server has no
/// sprites of its own, so it reads all of this from the prototypes' YAML.
/// </summary>
public sealed class RiftVisualsSystem : EntitySystem
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly IReflectionManager _reflection = default!;
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly SharedAppearanceSystem _appearance = default!;
    [Dependency] private readonly SharedMapSystem _map = default!;
    [Dependency] private readonly MarkingManager _markings = default!;
    [Dependency] private readonly InventorySystem _inventory = default!;

    private static readonly ResPath Textures = new("/Textures");

    /// <summary>
    /// Most layers one entity sends.
    /// </summary>
    public const int MaxLayers = 8;

    private sealed class ProtoLayer
    {
        public string? Rsi;
        public string? State;
        public bool Visible = true;
        public string? Color;
        public float OffsetX, OffsetY;
        public readonly List<string> Map = new();
    }

    private sealed record Change(string? State, bool? Visible, string? Color);

    private sealed class ProtoVisuals
    {
        public string? Rsi;
        public readonly List<ProtoLayer> Layers = new();

        /// <summary>
        /// The Sprite component's own offset (a tree stands 0.9 tiles above its tile's centre).
        /// </summary>
        public Vector2 Offset;

        /// <summary>
        /// The Sprite component's draw depth: things on one tile are drawn from the lowest up (grille under glass).
        /// </summary>
        public int DrawDepth;
        public string? IconRsi, IconState;

        /// <summary>
        /// GenericVisualizer: appearance key → layer key → data value → change.
        /// </summary>
        public readonly List<(string Key, string Layer, Dictionary<string, Change> Values)> Generic = new();

        public string? SmoothKey;
        public string SmoothBase = string.Empty;
        public string SmoothMode = "Corners";
        public readonly List<string> SmoothAdditional = new();
        public bool HasSmooth;

        /// <summary>
        /// SmoothEdge: edge layers drawn on the neighbouring tile wherever the neighbour doesn't smooth with this.
        /// </summary>
        public bool HasEdges;

        /// <summary>
        /// RandomSprite: layer key → the states (and colours) one is picked from.
        /// </summary>
        public readonly List<(string Key, List<(string State, string? Color)> Options)> Random = new();
    }

    private readonly Dictionary<string, ProtoVisuals?> _visuals = new();
    private readonly Dictionary<string, Enum?> _enums = new();
    private readonly Dictionary<string, string?> _defaultStates = new();
    private readonly Dictionary<string, HashSet<string>> _states = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<PrototypesReloadedEventArgs>(_ =>
        {
            _visuals.Clear();
            _defaultStates.Clear();
            _states.Clear();
        });
    }

    /// <summary>
    /// The layers to draw for an anchored entity, or null if its prototype has no sprite.
    /// </summary>
    public List<RiftLayer>? Layers(EntityUid uid) => Layers(uid, null);

    /// <summary>
    /// As <see cref="Layers(EntityUid)"/>, with the neighbours' smoothing keys given by the caller (a planet whose
    /// neighbouring tiles may not be spawned yet).
    /// </summary>
    public List<RiftLayer>? Layers(EntityUid uid, Func<int, int, string?>? neighbours)
    {
        if (MetaData(uid).EntityPrototype is not { } proto || Visuals(proto.ID) is not { } v)
            return null;

        var xform = Transform(uid);
        var keyAt = neighbours;
        if (keyAt == null && xform.Anchored && xform.GridUid is { } gridUid && TryComp(gridUid, out MapGridComponent? grid))
        {
            var pos = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
            keyAt = (dx, dy) => SmoothKeyOn(gridUid, grid, pos + new Vector2i(dx, dy), v);
        }

        TryComp(uid, out AppearanceComponent? appearance);
        TryComp(uid, out RandomSpriteComponent? random);
        return Compute(v, xform.LocalRotation, keyAt, layers =>
        {
            ApplyGeneric(uid, appearance, v, layers);
            ApplyDoor(uid, appearance, layers);
            ApplyLight(uid, appearance, layers);
            if (random != null)
            {
                foreach (var (key, (state, color)) in random.Selected)
                {
                    foreach (var layer in Mapped(layers, key))
                    {
                        layer.State = state;
                        if (color is { } c)
                            layer.Color = c.ToHex();
                    }
                }
            }
        });
    }

    /// <summary>
    /// The layers of a prototype that isn't spawned (a planet tile not loaded yet): as it would look at rotation 0,
    /// with neighbours given by their smoothing keys and the random sprite picked by <paramref name="seed"/>.
    /// </summary>
    public List<RiftLayer>? PrototypeLayers(string protoId, Func<int, int, string?> keyAt, int seed)
    {
        if (Visuals(protoId) is not { } v)
            return null;

        return Compute(v, Angle.Zero, keyAt, layers =>
        {
            foreach (var (key, options) in v.Random)
            {
                var (state, color) = options[(int) ((uint) seed % (uint) options.Count)];
                seed = seed * 31 + 7;
                foreach (var layer in Mapped(layers, key))
                {
                    layer.State = state;
                    if (color != null)
                        layer.Color = color;
                }
            }
        });
    }

    /// <summary>
    /// A prototype's draw depth (higher is drawn on top).
    /// </summary>
    public int DrawDepth(string protoId) => Visuals(protoId)?.DrawDepth ?? 0;

    /// <summary>
    /// The RSI direction (0 S, 1 N, 2 E, 3 W) a four-direction state shows at this rotation.
    /// </summary>
    private static int RsiDir(Angle rotation) => rotation.GetCardinalDir() switch
    {
        Direction.North => DirN,
        Direction.East => DirE,
        Direction.West => DirW,
        _ => DirS,
    };

    /// <summary>
    /// SpriteSystem's DirectionOffset turns: clockwise S→W→N→E, counter-clockwise S→E→N→W, flip S↔N, E↔W.
    /// </summary>
    private static int TurnCw(int dir) => dir switch { DirS => DirW, DirW => DirN, DirN => DirE, _ => DirS };
    private static int TurnCcw(int dir) => dir switch { DirS => DirE, DirE => DirN, DirN => DirW, _ => DirS };
    private static int TurnFlip(int dir) => dir switch { DirS => DirN, DirN => DirS, DirE => DirW, _ => DirE };

    /// <summary>
    /// The smoothing key of a prototype (null if it doesn't smooth), so callers can describe neighbours that aren't spawned.
    /// </summary>
    public string? SmoothKey(string protoId)
    {
        return Visuals(protoId) is { HasSmooth: true, SmoothKey: { } key } ? key : null;
    }

    /// <summary>
    /// Whether a smoothing key joins with a prototype.
    /// </summary>
    public bool JoinsKey(string protoId, string key) => Visuals(protoId) is { } v && Joins(v, key);

    /// <summary>
    /// Whether a smoothing key joins with this prototype (same key or one of its additional keys).
    /// </summary>
    private static bool Joins(ProtoVisuals v, string? key)
    {
        return key != null && (key == v.SmoothKey || v.SmoothAdditional.Contains(key));
    }

    private List<RiftLayer>? Compute(ProtoVisuals v, Angle rotation, Func<int, int, string?>? keyAt, Action<List<ProtoLayer>> apply)
    {
        var layers = v.Layers.Select(l => new ProtoLayer
        {
            Rsi = l.Rsi ?? v.Rsi, State = l.State, Visible = l.Visible, Color = l.Color,
        }).ToList();
        for (var i = 0; i < layers.Count; i++)
            layers[i].Map.AddRange(v.Layers[i].Map);

        apply(layers);

        if (v.HasEdges)
            ApplyEdges(v, keyAt, layers);

        var result = new List<RiftLayer>();
        foreach (var l in layers)
        {
            // A four-direction state shows the frame for the entity's rotation (others ignore it).
            if (l.Visible && l.Rsi != null && l.State != null && result.Count < MaxLayers)
                result.Add(new RiftLayer(l.Rsi, l.State, RsiDir(rotation), l.Color, l.OffsetX + v.Offset.X, l.OffsetY + v.Offset.Y));
        }

        if (v.HasSmooth && v.Rsi != null)
            Smooth(v, rotation, keyAt == null ? null : (dx, dy) => Joins(v, keyAt(dx, dy)), result);

        // Nothing in YAML says which state to show (visualizer-driven sprites): the Icon's, else a sensible one.
        if (result.Count == 0 && (v.IconRsi ?? v.Rsi) is { } fallbackRsi && (v.IconState ?? DefaultState(fallbackRsi)) is { } state)
            result.Add(new RiftLayer(fallbackRsi, state));

        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// SmoothEdge (rock): each edge layer sits on the neighbouring tile and shows only where that neighbour doesn't join.
    /// </summary>
    private static void ApplyEdges(ProtoVisuals v, Func<int, int, string?>? keyAt, List<ProtoLayer> layers)
    {
        foreach (var (name, dx, dy) in new[] { ("South", 0, -1), ("East", 1, 0), ("North", 0, 1), ("West", -1, 0) })
        {
            foreach (var layer in Mapped(layers, "enum.EdgeLayer." + name))
            {
                layer.OffsetX = dx;
                layer.OffsetY = dy;
                layer.Visible = keyAt != null && !Joins(v, keyAt(dx, dy));
            }
        }
    }

    #region Appearance

    private Enum? EnumRef(string reference)
    {
        if (_enums.TryGetValue(reference, out var cached))
            return cached;

        Enum? result = null;
        if (reference.StartsWith("enum.") && _reflection.TryParseEnumReference(reference, out var e, false))
            result = e;
        _enums[reference] = result;
        return result;
    }

    private static IEnumerable<ProtoLayer> Mapped(List<ProtoLayer> layers, string key)
    {
        return layers.Where(l => l.Map.Contains(key));
    }

    /// <summary>
    /// Appearance data, or false when the entity has none (asking without the component logs an error).
    /// </summary>
    private bool Data<T>(EntityUid uid, AppearanceComponent? appearance, Enum key, out T value)
    {
        value = default!;
        return appearance != null && _appearance.TryGetData(uid, key, out value, appearance);
    }

    private void ApplyGeneric(EntityUid uid, AppearanceComponent? appearance, ProtoVisuals v, List<ProtoLayer> layers)
    {
        if (v.Generic.Count == 0 || appearance == null)
            return;

        foreach (var (key, layerKey, values) in v.Generic)
        {
            if (EnumRef(key) is not { } e || !_appearance.TryGetData(uid, e, out object? data, appearance)
                || !values.TryGetValue(data.ToString() ?? string.Empty, out var change))
                continue;

            foreach (var layer in Mapped(layers, layerKey))
            {
                if (change.State != null)
                    layer.State = change.State;
                if (change.Visible is { } visible)
                    layer.Visible = visible;
                if (change.Color != null)
                    layer.Color = change.Color;
            }
        }
    }

    /// <summary>
    /// What DoorSystem, AirlockSystem, WeldableVisualizerSystem and WiresVisualizerSystem do on the client: the door's
    /// open/closed state, its status lights, the weld seam and the open maintenance panel. Their layers are visible
    /// in YAML and only these systems hide them, so without this every door would show all of them at once.
    /// </summary>
    private void ApplyDoor(EntityUid uid, AppearanceComponent? appearance, List<ProtoLayer> layers)
    {
        foreach (var layer in Mapped(layers, "enum.WeldableLayers.BaseWelded"))
            layer.Visible = Data(uid, appearance, WeldableVisuals.IsWelded, out bool welded) && welded;
        foreach (var layer in Mapped(layers, "enum.WiresVisualLayers.MaintenancePanel"))
            layer.Visible = Data(uid, appearance, WiresVisuals.MaintenancePanelState, out bool open) && open;

        if (!TryComp(uid, out DoorComponent? door))
            return;

        var state = door.State;
        foreach (var layer in Mapped(layers, "enum.DoorVisualLayers.Base"))
        {
            layer.State = state switch
            {
                DoorState.Open => door.OpenSpriteState,
                DoorState.Opening => door.OpeningSpriteState,
                DoorState.Closing => door.ClosingSpriteState,
                _ => door.ClosedSpriteState,
            };
        }

        bool bolted = false, emergency = false, unlit = false;
        if (Data(uid, appearance, PowerDeviceVisuals.Powered, out bool powered) && powered)
        {
            bolted = Data(uid, appearance, DoorVisuals.BoltLights, out bool lights) && lights
                     && state is DoorState.Closed or DoorState.Welded;
            emergency = Data(uid, appearance, DoorVisuals.EmergencyLights, out bool ea) && ea;
            unlit = state is DoorState.Closing or DoorState.Opening or DoorState.Denying or DoorState.Closed or DoorState.Open
                    && !bolted && !emergency;
        }

        TryComp(uid, out AirlockComponent? airlock);
        foreach (var layer in Mapped(layers, "enum.DoorVisualLayers.BaseUnlit"))
        {
            layer.Visible = unlit;
            if (airlock == null)
                continue;
            var unlitState = state switch
            {
                DoorState.Open => airlock.OpenSpriteState,
                DoorState.Opening => airlock.OpeningSpriteState,
                DoorState.Closing => airlock.ClosingSpriteState,
                DoorState.Denying => airlock.DenySpriteState,
                _ => airlock.ClosedSpriteState,
            };
            if (layer.Rsi != null && HasState(layer.Rsi, unlitState))
                layer.State = unlitState;
        }

        foreach (var layer in Mapped(layers, "enum.DoorVisualLayers.BaseBolted"))
            layer.Visible = bolted;
        foreach (var layer in Mapped(layers, "enum.DoorVisualLayers.BaseEmergencyAccess"))
            layer.Visible = emergency && state is not (DoorState.Open or DoorState.Opening or DoorState.Closing) && !bolted;
    }

    private void ApplyLight(EntityUid uid, AppearanceComponent? appearance, List<ProtoLayer> layers)
    {
        if (!Data(uid, appearance, PoweredLightVisuals.BulbState, out PoweredLightState bulb))
            return;

        var state = bulb switch
        {
            PoweredLightState.Empty => "empty",
            PoweredLightState.On => "on",
            PoweredLightState.Off => "off",
            PoweredLightState.Broken => "broken",
            _ => "burn",
        };
        foreach (var layer in Mapped(layers, "enum.PoweredLightLayers.Base"))
            layer.State = state;
        foreach (var layer in Mapped(layers, "enum.PoweredLightLayers.Glow"))
            layer.Visible = bulb == PoweredLightState.On;
    }

    #endregion

    #region Smoothing

    // Same values as IconSmoothSystem's CornerFill and CardinalConnectDirs, which name the RSI states.
    private const int CounterClockwise = 1, Diagonal = 2, Clockwise = 4;
    private const int North = 1, South = 2, East = 4, West = 8;

    // RSI directions: 0 S, 1 N, 2 E, 3 W.
    private const int DirS = 0, DirN = 1, DirE = 2, DirW = 3;

    /// <summary>
    /// Whether an anchored neighbour at <paramref name="tile"/> smooths with this entity, as IconSmoothSystem's
    /// MatchingEntity decides it (same key or one of the additional keys).
    /// </summary>
    /// <summary>
    /// The smoothing key on an anchored tile that joins with <paramref name="v"/>, else any smoothing key there, else null.
    /// </summary>
    private string? SmoothKeyOn(EntityUid gridUid, MapGridComponent grid, Vector2i tile, ProtoVisuals v)
    {
        string? any = null;
        var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, tile);
        while (anchored.MoveNext(out var ent))
        {
            if (MetaData(ent.Value).EntityPrototype is not { } other || Visuals(other.ID) is not { HasSmooth: true, SmoothKey: { } key })
                continue;
            if (Joins(v, key))
                return key;
            any ??= key;
        }

        return any;
    }

    private void Smooth(ProtoVisuals v, Angle rotation, Func<int, int, bool>? at, List<RiftLayer> result)
    {
        var rsi = v.Rsi!;
        if (at == null)
        {
            if (v.SmoothMode is "Corners")
                AddCorners(result, rsi, v.SmoothBase, DirS, 0, 0, 0, 0);
            else if (v.SmoothMode is not "NoSprite")
                SetFirst(result, rsi, $"{v.SmoothBase}0");
            return;
        }

        bool At(int dx, int dy) => at(dx, dy);

        switch (v.SmoothMode)
        {
            case "Corners":
            {
                int ne = 0, se = 0, sw = 0, nw = 0;
                if (At(0, 1)) { ne |= CounterClockwise; nw |= Clockwise; }
                if (At(1, 1)) ne |= Diagonal;
                if (At(1, 0)) { ne |= Clockwise; se |= CounterClockwise; }
                if (At(1, -1)) se |= Diagonal;
                if (At(0, -1)) { se |= Clockwise; sw |= CounterClockwise; }
                if (At(-1, -1)) sw |= Diagonal;
                if (At(-1, 0)) { sw |= Clockwise; nw |= CounterClockwise; }
                if (At(-1, 1)) nw |= Diagonal;

                // IconSmoothSystem hands the corners round with the entity's rotation.
                (ne, nw, sw, se) = rotation.GetCardinalDir() switch
                {
                    Direction.North => (sw, se, ne, nw),
                    Direction.West => (se, ne, nw, sw),
                    Direction.South => (ne, nw, sw, se),
                    _ => (nw, sw, se, ne),
                };
                AddCorners(result, rsi, v.SmoothBase, RsiDir(rotation), ne, se, sw, nw);
                break;
            }
            case "CardinalFlags":
            {
                var dirs = 0;
                if (At(0, 1)) dirs |= North;
                if (At(0, -1)) dirs |= South;
                if (At(1, 0)) dirs |= East;
                if (At(-1, 0)) dirs |= West;
                SetFirst(result, rsi, $"{v.SmoothBase}{dirs}");
                break;
            }
            case "Diagonal":
            case "DiagonalNF":
            {
                // The three tiles a diagonal piece leans on, turned with it.
                var matching = true;
                foreach (var n in new[] { new Vector2(1, 0), new Vector2(1, -1), new Vector2(0, -1) })
                {
                    var r = rotation.RotateVec(n);
                    matching &= At((int) MathF.Round(r.X), (int) MathF.Round(r.Y));
                }

                SetFirst(result, rsi, $"{v.SmoothBase}{(matching ? 1 : 0)}");
                break;
            }
        }
    }

    /// <summary>
    /// The four corner layers IconSmoothSystem adds on top of the sprite. Each corner state is a four-direction RSI
    /// state, and each corner layer is turned by a fixed offset from the south-facing sprite: SE none, NE
    /// counter-clockwise (east), NW flip (north), SW clockwise (west), all turned with the entity.
    /// </summary>
    private static void AddCorners(List<RiftLayer> result, string rsi, string stateBase, int baseDir, int ne, int se, int sw, int nw)
    {
        // The sprite faces the entity's rotation; each corner layer is offset from that, as SetCornerLayers sets them.
        result.Add(new RiftLayer(rsi, $"{stateBase}{se}", baseDir));
        result.Add(new RiftLayer(rsi, $"{stateBase}{ne}", TurnCcw(baseDir)));
        result.Add(new RiftLayer(rsi, $"{stateBase}{nw}", TurnFlip(baseDir)));
        result.Add(new RiftLayer(rsi, $"{stateBase}{sw}", TurnCw(baseDir)));
    }

    private static void SetFirst(List<RiftLayer> result, string rsi, string state)
    {
        if (result.Count > 0)
            result[0] = result[0] with { State = state };
        else
            result.Add(new RiftLayer(rsi, state));
    }

    #endregion

    #region People

    /// <summary>
    /// Most layers one person sends (body parts, markings and worn clothing).
    /// </summary>
    public const int MaxPersonLayers = 40;

    // ClientClothingSystem's names of the inventory slots in the RSI states.
    private static readonly Dictionary<string, string> SlotStates = new()
    {
        { "head", "HELMET" }, { "eyes", "EYES" }, { "ears", "EARS" }, { "mask", "MASK" },
        { "outerClothing", "OUTERCLOTHING" }, { "jumpsuit", "INNERCLOTHING" }, { "neck", "NECK" },
        { "back", "BACKPACK" }, { "belt", "BELT" }, { "gloves", "HAND" }, { "shoes", "FEET" }, { "id", "IDCARD" },
        { "pocket1", "POCKET1" }, { "pocket2", "POCKET2" }, { "suitstorage", "SUITSTORAGE" },
    };

    private static string Hex(Color color) => color.ToHex();

    /// <summary>
    /// A person as the SS14 client draws them, bottom layer first: the species' body parts (skin colour, sex),
    /// markings and hair with their colours, and the clothing in each slot, in the order of the mob's sprite layers.
    /// </summary>
    public List<RiftLayer> PersonLayers(EntityUid uid, HumanoidAppearanceComponent humanoid)
    {
        var result = new List<RiftLayer>();
        if (MetaData(uid).EntityPrototype is not { } proto || Visuals(proto.ID) is not { } v
            || !_proto.TryIndex(humanoid.Species, out var species)
            || !_proto.TryIndex(species.SpriteSet, out var baseSprites))
            return result;

        TryComp(uid, out InventoryComponent? inventory);

        foreach (var layer in v.Layers)
        {
            if (result.Count >= MaxPersonLayers)
                break;

            foreach (var key in layer.Map)
            {
                if (key.StartsWith("enum.HumanoidVisualLayers.")
                    && Enum.TryParse<HumanoidVisualLayers>(key["enum.HumanoidVisualLayers.".Length..], out var part))
                {
                    BodyPart(humanoid, baseSprites, part, result);
                }
                else if (inventory != null && _inventory.TryGetSlotEntity(uid, key, out var item, inventory))
                {
                    Clothing(item.Value, key, inventory.SpeciesId, result);
                }
            }
        }

        if (result.Count > MaxPersonLayers)
            result.RemoveRange(MaxPersonLayers, result.Count - MaxPersonLayers);
        return result;
    }

    private void BodyPart(HumanoidAppearanceComponent humanoid, HumanoidSpeciesBaseSpritesPrototype baseSprites,
        HumanoidVisualLayers part, List<RiftLayer> result)
    {
        if (humanoid.HiddenLayers.ContainsKey(part) || humanoid.PermanentlyHidden.Contains(part))
            return;

        string? id;
        Color? color = null;
        if (humanoid.CustomBaseLayers.TryGetValue(part, out var custom))
        {
            id = custom.Id;
            color = custom.Color;
        }
        else if (baseSprites.Sprites.TryGetValue(part, out var speciesId))
        {
            id = HumanoidVisualLayersExtension.GetSexMorph(part, humanoid.Sex, speciesId);
        }
        else
        {
            return;
        }

        if (id == null || !_proto.TryIndex<HumanoidSpeciesSpriteLayer>(id, out var layer))
            return;

        if (layer.MatchSkin)
            color = humanoid.SkinColor.WithAlpha(layer.LayerAlpha);
        if (part == HumanoidVisualLayers.Eyes)
            color = humanoid.EyeColor;

        if (layer.BaseSprite is SpriteSpecifier.Rsi rsi)
            result.Add(new RiftLayer(rsi.RsiPath.ToString(), rsi.RsiState, -1, color is { } c ? Hex(c) : null));

        if (!layer.AllowsMarkings)
            return;

        foreach (var list in humanoid.MarkingSet.Markings.Values)
        {
            foreach (var marking in list)
            {
                if (!marking.Visible || !_markings.TryGetMarking(marking, out var markingProto) || markingProto.BodyPart != part)
                    continue;

                for (var j = 0; j < markingProto.Sprites.Count; j++)
                {
                    if (markingProto.Sprites[j] is not SpriteSpecifier.Rsi markingRsi)
                        continue;
                    var markingColor = j < marking.MarkingColors.Count ? marking.MarkingColors[j] : Color.White;
                    result.Add(new RiftLayer(markingRsi.RsiPath.ToString(), markingRsi.RsiState, -1, Hex(markingColor)));
                }
            }
        }
    }

    /// <summary>
    /// What ClientClothingSystem draws for an item in a slot: its ClothingVisuals for the slot (species first),
    /// else the default <c>[prefix-]equipped-SLOT[-species]</c> state of its RSI.
    /// </summary>
    private void Clothing(EntityUid item, string slot, string? speciesId, List<RiftLayer> result)
    {
        if (!TryComp(item, out ClothingComponent? clothing))
            return;

        var itemRsi = clothing.RsiPath
                      ?? (MetaData(item).EntityPrototype is { } itemProto ? Visuals(itemProto.ID)?.Rsi : null);

        // Read only: ClothingComponent's access rules don't let other systems call into its collections.
        IReadOnlyDictionary<string, List<PrototypeLayerData>> visuals = clothing.ClothingVisuals;
        if (speciesId != null && visuals.TryGetValue($"{slot}-{speciesId}", out var layers)
            || visuals.TryGetValue(slot, out layers))
        {
            foreach (var data in layers)
            {
                var rsi = data.RsiPath ?? itemRsi;
                if (data.Visible == false || rsi == null || data.State == null)
                    continue;
                var state = speciesId != null && HasState(rsi, $"{data.State}-{speciesId}") ? $"{data.State}-{speciesId}" : data.State;
                result.Add(new RiftLayer(rsi, state, -1, data.Color is { } c ? Hex(c) : null));
            }

            return;
        }

        if (itemRsi == null)
            return;

        var slotName = SlotStates.GetValueOrDefault(slot, slot);
        var defaultState = !string.IsNullOrEmpty(clothing.EquippedPrefix)
            ? $"{clothing.EquippedPrefix}-equipped-{slotName}"
            : $"equipped-{slotName}";
        if (clothing.EquippedState != null)
            defaultState = clothing.EquippedState;

        if (speciesId != null && HasState(itemRsi, $"{defaultState}-{speciesId}"))
            result.Add(new RiftLayer(itemRsi, $"{defaultState}-{speciesId}"));
        else if (HasState(itemRsi, defaultState))
            result.Add(new RiftLayer(itemRsi, defaultState));
    }

    #endregion

    #region Prototype YAML

    private static string? Value(MappingDataNode node, string key)
    {
        return node.TryGet(key, out ValueDataNode? value) ? value.Value : null;
    }

    /// <summary>
    /// A YAML colour (hex or a name) as <c>#rrggbbaa</c>, or null.
    /// </summary>
    private static string? ColorValue(string? value)
    {
        if (value == null)
            return null;
        if (Color.TryFromHex(value) is { } hex)
            return hex.ToHex();
        return Color.TryFromName(value, out var named) ? named.ToHex() : null;
    }

    private ProtoVisuals? Visuals(string id)
    {
        if (_visuals.TryGetValue(id, out var cached))
            return cached;

        ProtoVisuals? v = null;
        var components = PrototypeYaml.Components(_proto, id);
        {
            var found = new ProtoVisuals();
            var hasSprite = false;
            foreach (var (type, comp) in components)
            {
                switch (type)
                {
                    case "Sprite":
                        hasSprite = true;
                        ReadSprite(comp, found);
                        break;
                    case "Icon":
                        found.IconRsi = Value(comp, "sprite");
                        found.IconState = Value(comp, "state");
                        break;
                    case "GenericVisualizer":
                        ReadGeneric(comp, found);
                        break;
                    case "SmoothEdge":
                        found.HasEdges = true;
                        break;
                    case "RandomSprite":
                        ReadRandom(comp, found);
                        break;
                    case "IconSmooth":
                        found.HasSmooth = Value(comp, "enabled") != "false";
                        found.SmoothKey = Value(comp, "key");
                        found.SmoothBase = Value(comp, "base") ?? string.Empty;
                        found.SmoothMode = Value(comp, "mode") ?? "Corners";
                        if (comp.TryGet("additionalKeys", out SequenceDataNode? keys))
                            found.SmoothAdditional.AddRange(keys.OfType<ValueDataNode>().Select(k => k.Value));
                        break;
                }
            }

            if (hasSprite)
                v = found;
        }

        _visuals[id] = v;
        return v;
    }

    private static void ReadSprite(MappingDataNode comp, ProtoVisuals v)
    {
        v.Rsi = Value(comp, "sprite");
        if (Value(comp, "drawdepth") is { } depth && Enum.TryParse<Content.Shared.DrawDepth.DrawDepth>(depth, out var parsed))
            v.DrawDepth = (int) parsed;
        if (Value(comp, "offset") is { } offset)
        {
            var parts = offset.Split(',');
            if (parts.Length == 2
                && float.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ox)
                && float.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var oy))
                v.Offset = new Vector2(ox, oy);
        }
        if (comp.TryGet("layers", out SequenceDataNode? layerNodes))
        {
            foreach (var l in layerNodes)
            {
                if (l is not MappingDataNode node)
                    continue;

                var layer = new ProtoLayer
                {
                    Rsi = Value(node, "sprite"),
                    State = Value(node, "state"),
                    Visible = !string.Equals(Value(node, "visible"), "false", StringComparison.OrdinalIgnoreCase),
                    Color = ColorValue(Value(node, "color")),
                };
                if (node.TryGet("map", out SequenceDataNode? map))
                    layer.Map.AddRange(map.OfType<ValueDataNode>().Select(k => k.Value));
                v.Layers.Add(layer);
            }
        }
        else if (Value(comp, "state") is { } state)
        {
            v.Layers.Add(new ProtoLayer { State = state, Color = ColorValue(Value(comp, "color")) });
        }
    }

    private static void ReadRandom(MappingDataNode comp, ProtoVisuals v)
    {
        if (!comp.TryGet("available", out SequenceDataNode? groups))
            return;

        // Only the first group is used unless getAllGroups; for a planet's trees there is one group anyway.
        foreach (var group in groups)
        {
            if (group is not MappingDataNode byKey)
                continue;
            foreach (var (key, statesNode) in byKey)
            {
                if (statesNode is not MappingDataNode states)
                    continue;
                var options = new List<(string, string?)>();
                foreach (var (state, colorNode) in states)
                    options.Add((state, colorNode is ValueDataNode c ? ColorValue(c.Value) : null));
                if (options.Count > 0)
                    v.Random.Add((key, options));
            }
            break;
        }
    }

    private static void ReadGeneric(MappingDataNode comp, ProtoVisuals v)
    {
        if (!comp.TryGet("visuals", out MappingDataNode? visuals))
            return;

        foreach (var (keyNode, layersNode) in visuals)
        {
            if (layersNode is not MappingDataNode byLayer)
                continue;

            foreach (var (layerNode, valuesNode) in byLayer)
            {
                if (valuesNode is not MappingDataNode byValue)
                    continue;

                var values = new Dictionary<string, Change>(StringComparer.OrdinalIgnoreCase);
                foreach (var (valueNode, changeNode) in byValue)
                {
                    if (changeNode is not MappingDataNode change)
                        continue;
                    bool? visible = Value(change, "visible") is { } vis ? vis.Equals("true", StringComparison.OrdinalIgnoreCase) : null;
                    values[valueNode] = new Change(Value(change, "state"), visible, ColorValue(Value(change, "color")));
                }

                v.Generic.Add((keyNode, layerNode, values));
            }
        }
    }

    /// <summary>
    /// The state names of an RSI, read from its meta.json once.
    /// </summary>
    private HashSet<string> States(string rsi)
    {
        if (_states.TryGetValue(rsi, out var cached))
            return cached;

        var names = new HashSet<string>();
        var ordered = new List<string>();
        var path = new ResPath(rsi);
        var dir = path.IsRooted ? path : Textures / path;
        try
        {
            if (_res.TryContentFileRead(dir / "meta.json", out var stream))
            {
                using (stream)
                using (var meta = JsonDocument.Parse(stream))
                {
                    foreach (var st in meta.RootElement.GetProperty("states").EnumerateArray())
                    {
                        if (st.GetProperty("name").GetString() is { } name && names.Add(name))
                            ordered.Add(name);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
        }

        _states[rsi] = names;
        _defaultStates[rsi] = names.Contains("full") ? "full" : names.Contains("icon") ? "icon" : ordered.FirstOrDefault();
        return names;
    }

    private bool HasState(string rsi, string state) => States(rsi).Contains(state);

    private readonly Dictionary<string, List<string>> _orderedStates = new();

    /// <summary>
    /// The state names of an RSI in meta.json order (explosions pick their fire frames by it).
    /// </summary>
    public IReadOnlyList<string> OrderedStates(string rsi)
    {
        if (_orderedStates.TryGetValue(rsi, out var cached))
            return cached;

        var ordered = new List<string>();
        var path = new ResPath(rsi);
        var dir = path.IsRooted ? path : Textures / path;
        try
        {
            if (_res.TryContentFileRead(dir / "meta.json", out var stream))
            {
                using (stream)
                using (var meta = JsonDocument.Parse(stream))
                {
                    foreach (var st in meta.RootElement.GetProperty("states").EnumerateArray())
                    {
                        if (st.GetProperty("name").GetString() is { } name)
                            ordered.Add(name);
                    }
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
        }

        _orderedStates[rsi] = ordered;
        return ordered;
    }

    /// <summary>
    /// "full", then "icon", then the first state of an RSI, or null.
    /// </summary>
    private string? DefaultState(string rsi)
    {
        States(rsi);
        return _defaultStates.GetValueOrDefault(rsi);
    }

    #endregion
}
