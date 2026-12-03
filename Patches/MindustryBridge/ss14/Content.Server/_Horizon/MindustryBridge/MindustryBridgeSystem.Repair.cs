using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Interaction;
using Content.Shared.Stacks;
using Content.Shared.Tools.Systems;
using Robust.Shared.Map;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Building work across the bridge.
/// <list type="bullet">
/// <item>A crowbar on a Mindustry building's stand-in takes the building down there, as a drone deconstructing it
/// would (<c>deconstruct {id, x, y[, space]}</c>); what it gives back (<c>deconstructed {id, items}</c>) falls here as
/// SS14 things, what has none goes to Mindustry's core.</item>
/// <item>A welder on one mends the building there by a quarter of its health (<c>repair {x, y[, space], fraction}</c>).</item>
/// <item>The health of SS14 buildings on the planet goes to Mindustry (<c>planet-health {cells: [[x, y, fraction]]}</c>),
/// so its players see the damage and its menders and repair projectors mend them; what they mend comes back
/// (<c>planet-heal {heals: [[x, y, fraction]]}</c>) and heals the SS14 building by that share of its strength.</item>
/// </list>
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly SharedToolSystem _tool = default!;
    [Dependency] private readonly Content.Server.Destructible.DestructibleSystem _destructibleServer = default!;

    private static readonly string PryingQuality = "Prying", WeldingQuality = "Welding";
    private const float DeconstructDelay = 3f, RepairDelay = 2f, RepairFraction = 0.25f;

    private readonly Dictionary<long, EntityCoordinates> _deconstructs = new();

    /// <summary>
    /// Health shares last sent per planet cell, and the cells whose health may have changed.
    /// </summary>
    private readonly Dictionary<Vector2i, float> _planetHealthSent = new();
    private readonly HashSet<Vector2i> _planetHealthDirty = new();

    private void InitializeRepair()
    {
        SubscribeLocalEvent<MindustryRiftProxyComponent, MindustryProxyDeconstructDoAfterEvent>(OnProxyDeconstructed);
        SubscribeLocalEvent<MindustryRiftProxyComponent, MindustryProxyRepairDoAfterEvent>(OnProxyRepaired);
        SubscribeLocalEvent<DamageableComponent, DamageChangedEvent>(OnPlanetThingDamaged);
    }

    /// <summary>
    /// A tool on a building's stand-in: a crowbar takes it down, a welder mends it. False if it is neither.
    /// </summary>
    private bool TryProxyTool(EntityUid proxy, MindustryRiftProxyComponent comp, InteractUsingEvent args)
    {
        if (comp.Kind == "unit")
            return false;

        if (_tool.HasQuality(args.Used, PryingQuality))
        {
            _tool.UseTool(args.Used, args.User, proxy, DeconstructDelay, PryingQuality, new MindustryProxyDeconstructDoAfterEvent());
            return true;
        }

        if (_tool.HasQuality(args.Used, WeldingQuality))
        {
            _tool.UseTool(args.Used, args.User, proxy, RepairDelay, WeldingQuality, new MindustryProxyRepairDoAfterEvent(), fuel: 5f);
            return true;
        }

        return false;
    }

    private JsonObject? ProxyMessage(EntityUid proxy, string type)
    {
        if (!Connected || _conn == null || !TryOrigin(proxy, out var origin, out var space))
            return null;
        var message = new JsonObject { ["type"] = type, ["x"] = origin.X, ["y"] = origin.Y };
        if (space != null)
            message["space"] = space;
        return message;
    }

    private void OnProxyDeconstructed(EntityUid uid, MindustryRiftProxyComponent comp, MindustryProxyDeconstructDoAfterEvent args)
    {
        if (args.Cancelled || args.Handled || ProxyMessage(uid, "deconstruct") is not { } message)
            return;
        args.Handled = true;
        var id = _nextHandRequest++;
        message["id"] = id;
        _deconstructs[id] = Transform(uid).Coordinates;
        _conn!.Send(message);
    }

    /// <summary>
    /// Mindustry took the building down: what it gave back falls where it stood.
    /// </summary>
    private void HandleDeconstructed(JsonObject message)
    {
        if ((long?) message["id"] is not { } id || !_deconstructs.Remove(id, out var where) || message["items"] is not JsonObject items)
            return;

        foreach (var (item, node) in items)
        {
            if ((int?) node is not { } amount || amount is <= 0 or > 10000
                || !_toStack.TryGetValue(item, out var stackType) || !_proto.TryIndex<StackPrototype>(stackType, out var stackProto))
                continue;
            _stack.SpawnMultiple(stackProto.Spawn, amount, where);
        }
    }

    private void OnProxyRepaired(EntityUid uid, MindustryRiftProxyComponent comp, MindustryProxyRepairDoAfterEvent args)
    {
        if (args.Cancelled || args.Handled || ProxyMessage(uid, "repair") is not { } message)
            return;
        args.Handled = true;
        message["fraction"] = RepairFraction;
        _conn!.Send(message);
    }

    #region Health of SS14 buildings on the planet

    private static bool IsTeamKind(string kind) =>
        kind is Building or StorageKind or MachineKind or PowerKind or LiquidKind or Door or DoorOpen;

    private void OnPlanetThingDamaged(EntityUid uid, DamageableComponent comp, DamageChangedEvent args)
    {
        if (!_planetSynced || PlanetLink is not { } link || IsOurs(uid))
            return;
        var xform = Transform(uid);
        if (!xform.Anchored || xform.MapUid != link.Map)
            return;
        var pos = _transform.GetWorldPosition(xform);
        _planetHealthDirty.Add(new Vector2i((int) MathF.Floor(pos.X), (int) MathF.Floor(pos.Y)));
    }

    /// <summary>
    /// How whole an SS14 building is: 1 undamaged, 0 about to break.
    /// </summary>
    private float HealthShare(EntityUid uid)
    {
        if (!TryComp(uid, out DamageableComponent? damageable))
            return 1f;
        var destroyedAt = _destructibleServer.DestroyedAt(uid);
        if (destroyedAt == FixedPoint2.MaxValue || destroyedAt <= FixedPoint2.Zero)
            return 1f;
        return Math.Clamp(1f - damageable.TotalDamage.Float() / destroyedAt.Float(), 0f, 1f);
    }

    /// <summary>
    /// Sends the health of SS14 buildings whose damage changed (all damaged ones after the planet is sent).
    /// </summary>
    private void FlushPlanetHealth()
    {
        if (_planetHealthDirty.Count == 0 || _conn == null || PlanetLink is not { } link)
            return;

        var cells = new JsonArray();
        foreach (var tile in _planetHealthDirty)
        {
            var x = tile.X - link.Origin.X;
            var y = tile.Y - link.Origin.Y;
            if (x < 0 || y < 0 || x >= link.Size || y >= link.Size || !IsTeamKind(_planetKinds[y * link.Size + x]))
                continue;
            var (_, _, real, _) = PlanetCell(tile);
            var share = real is { } uid ? MathF.Round(HealthShare(uid), 3) : 1f;
            if (_planetHealthSent.GetValueOrDefault(tile, 1f) == share)
                continue;
            _planetHealthSent[tile] = share;
            cells.Add(new JsonArray(x, y, share));
        }

        _planetHealthDirty.Clear();
        if (cells.Count > 0)
            _conn.Send(new JsonObject { ["type"] = "planet-health", ["cells"] = cells });
    }

    /// <summary>
    /// After the planet is sent: every SS14 building there that is already damaged.
    /// </summary>
    private void MarkPlanetHealthAll()
    {
        _planetHealthSent.Clear();
        for (var i = 0; i < _planetKinds.Length; i++)
        {
            if (IsTeamKind(_planetKinds[i]))
                _planetHealthDirty.Add(_planetOrigin + new Vector2i(i % _planetSize, i / _planetSize));
        }
    }

    /// <summary>
    /// Mindustry's menders mended SS14 buildings: <c>planet-heal {heals: [[x, y, fraction]]}</c>, a share of the
    /// building's whole strength each. The damage it has heals by that much, every type alike.
    /// </summary>
    private void HandlePlanetHeal(JsonObject message)
    {
        if (!_planetSynced || message["heals"] is not JsonArray heals)
            return;

        foreach (var node in heals.Take(2000))
        {
            if (node is not JsonArray h || h.Count < 3 || (int?) h[0] is not { } x || (int?) h[1] is not { } y
                || (float?) h[2] is not { } fraction || !float.IsFinite(fraction) || fraction <= 0f
                || x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
                continue;

            var (_, _, real, _) = PlanetCell(_planetOrigin + new Vector2i(x, y));
            if (real is not { } uid || !TryComp(uid, out DamageableComponent? damageable) || damageable.TotalDamage <= FixedPoint2.Zero)
                continue;
            var destroyedAt = _destructibleServer.DestroyedAt(uid);
            if (destroyedAt == FixedPoint2.MaxValue)
                continue;

            var heal = Math.Min(fraction, 1f) * destroyedAt.Float();
            var total = damageable.TotalDamage.Float();
            var spec = new DamageSpecifier();
            foreach (var (type, value) in damageable.Damage.DamageDict)
            {
                if (value > FixedPoint2.Zero)
                    spec.DamageDict[type] = -FixedPoint2.New(Math.Min(value.Float(), heal * value.Float() / total));
            }
            _damageable.TryChangeDamage(uid, spec, ignoreResistances: true);
        }
    }

    #endregion
}
