using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;
using Content.Shared.Humanoid;
using Content.Shared.Mobs.Components;
using Content.Shared.NPC.Components;
using Content.Shared.NPC.Systems;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// The two sides at war on the planet: Mindustry's aggressors are the Syndicate, its Sharded are NanoTrasen.
/// <list type="bullet">
/// <item>Mindustry units on the planet (<c>planet-units</c>) stand here as mobs of their faction, so NanoTrasen
/// turrets shoot the aggressors and Syndicate ones the Sharded; hits on them go to the unit there
/// (<c>planet-unit-damage</c>) and are cleared here. A unit gone there goes here.</item>
/// <item>Living NanoTrasen and Syndicate mobs on the planet go there (<c>planet-mobs</c>) and stand as units of the
/// matching side, which Mindustry turrets and units fight; hits on them come back (<c>planet-mob-damage</c>) and
/// damage the mob here, as the shot's kind would.</item>
/// </list>
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly NpcFactionSystem _faction = default!;

    private static readonly string NanoTrasenFaction = "NanoTrasen";
    private static readonly string SyndicateFaction = "Syndicate";
    private const string UnitMirrorPrototype = "MindustryUnitMirror";
    private const float MobsInterval = 0.2f;

    private readonly Dictionary<int, EntityUid> _unitMirrors = new();
    private readonly Dictionary<EntityUid, int> _mirrorUnit = new();
    private readonly Dictionary<int, float> _outgoingUnitDamage = new();
    private float _mobsAccumulator;

    /// <summary>
    /// Mindustry units standing here, by their Mindustry id.
    /// </summary>
    public IReadOnlyDictionary<int, EntityUid> UnitMirrors => _unitMirrors;

    private Vector2 PlanetToWorld(float x, float y) => new(_planetOrigin.X + x + 0.5f, _planetOrigin.Y + y + 0.5f);

    private void ClearUnitMirrors()
    {
        foreach (var mirror in _unitMirrors.Values)
        {
            if (!TerminatingOrDeleted(mirror))
                QueueDel(mirror);
        }

        _unitMirrors.Clear();
        _mirrorUnit.Clear();
        _outgoingUnitDamage.Clear();
    }

    /// <summary>
    /// Mindustry's units on the planet: <c>[id, x, y, side, type, rot]</c>, side <c>syndicate</c> or <c>nt</c>.
    /// </summary>
    private void HandlePlanetUnits(JsonObject message)
    {
        if (!_planetSynced || _planetMap is not { } map || message["units"] is not JsonArray units)
            return;

        var mapId = Comp<MapComponent>(map).MapId;
        var seen = new HashSet<int>();
        foreach (var node in units)
        {
            if (node is not JsonArray u || u.Count < 6 || (int?) u[0] is not { } id || (float?) u[1] is not { } x
                || (float?) u[2] is not { } y || (string?) u[3] is not { } side || (string?) u[4] is not { } type
                || (float?) u[5] is not { } rot || !float.IsFinite(x) || !float.IsFinite(y) || seen.Count >= 500)
                continue;

            var faction = side == "syndicate" ? SyndicateFaction : NanoTrasenFaction;
            var world = PlanetToWorld(x, y);
            if (!_unitMirrors.TryGetValue(id, out var mirror) || TerminatingOrDeleted(mirror))
            {
                mirror = Spawn(UnitMirrorPrototype, new MapCoordinates(world, mapId));
                _faction.ClearFactions(mirror);
                _faction.AddFaction(mirror, faction);
                _unitMirrors[id] = mirror;
                _mirrorUnit[mirror] = id;
                var key = "md:unit:" + type;
                RequestMindustrySprite(key);
                var comp = EnsureComp<MindustryRiftProxyComponent>(mirror);
                comp.Kind = "unit";
                comp.Key = key;
                comp.File = type + ".png";
                comp.LayerKeys = new() { key };
                comp.LayerFiles = new() { type + ".png" };
                comp.Rotation = rot - 90f; // Mindustry unit sprites face up, its rotation 0 is east
                Dirty(mirror, comp);
            }
            else
            {
                _transform.SetWorldPosition(mirror, world);
                if (TryComp<MindustryRiftProxyComponent>(mirror, out var comp) && MathF.Abs(comp.Rotation - (rot - 90f)) > 10f)
                {
                    comp.Rotation = rot - 90f;
                    Dirty(mirror, comp);
                }
            }

            seen.Add(id);
        }

        foreach (var (id, mirror) in _unitMirrors.ToArray())
        {
            if (seen.Contains(id))
                continue;
            if (!TerminatingOrDeleted(mirror))
                QueueDel(mirror);
            _unitMirrors.Remove(id);
            _mirrorUnit.Remove(mirror);
        }
    }

    /// <summary>
    /// A hit on a Mindustry unit standing here: counted for the unit there, cleared here. True if it was one.
    /// </summary>
    private bool UnitMirrorDamaged(EntityUid uid, DamageChangedEvent args)
    {
        if (!_mirrorUnit.TryGetValue(uid, out var id))
            return false;

        if (args.DamageIncreased && args.DamageDelta is { } delta)
        {
            var total = 0f;
            foreach (var (type, value) in delta.DamageDict)
            {
                if (value > FixedPoint2.Zero)
                    total += value.Float() * ToMindustryWeight.GetValueOrDefault(type, 1f);
            }

            total *= DamageScale;
            if (total > 0f)
                _outgoingUnitDamage[id] = _outgoingUnitDamage.GetValueOrDefault(id) + total;
        }

        _resettingDamage = true;
        try
        {
            _damageable.SetAllDamage(uid, args.Damageable, FixedPoint2.Zero);
        }
        finally
        {
            _resettingDamage = false;
        }

        return true;
    }

    private void UpdateWar(float frameTime)
    {
        _mobsAccumulator += frameTime;
        if (_mobsAccumulator < MobsInterval)
            return;
        _mobsAccumulator = 0f;

        if (!Connected || _conn == null || !_planetSynced || _planetMap is not { } map)
        {
            if (_unitMirrors.Count > 0 && !_planetSynced)
                ClearUnitMirrors();
            return;
        }

        if (_outgoingUnitDamage.Count > 0)
        {
            var hits = new JsonArray();
            foreach (var (id, amount) in _outgoingUnitDamage)
                hits.Add(new JsonArray(id, MathF.Round(amount, 2)));
            _outgoingUnitDamage.Clear();
            _conn.Send(new JsonObject { ["type"] = "planet-unit-damage", ["hits"] = hits });
        }

        SendUnitStatuses();

        var mobs = new JsonArray();
        var query = EntityQueryEnumerator<NpcFactionMemberComponent, MobStateComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var member, out var state, out var xform) && mobs.Count < 300)
        {
            if (xform.MapUid != map || _mirrorUnit.ContainsKey(uid) || !_mobState.IsAlive(uid, state))
                continue;

            string side;
            if (_faction.IsMember((uid, member), SyndicateFaction))
                side = "syndicate";
            else if (_faction.IsMember((uid, member), NanoTrasenFaction))
                side = "nt";
            else
                continue;

            var world = _transform.GetWorldPosition(xform);
            var x = world.X - _planetOrigin.X - 0.5f;
            var y = world.Y - _planetOrigin.Y - 0.5f;
            if (x < 0 || y < 0 || x >= _planetSize || y >= _planetSize)
                continue;

            var layers = TryComp<HumanoidAppearanceComponent>(uid, out var humanoid)
                ? _visuals.PersonLayers(uid, humanoid)
                : _visuals.Layers(uid) ?? new();
            var rotation = (float) _transform.GetWorldRotation(xform).Reduced().Degrees;
            mobs.Add(new JsonArray(GetNetEntity(uid).Id.ToString(), MathF.Round(x, 2), MathF.Round(y, 2), side,
                MathF.Round(rotation), LayersJson(layers)));
        }

        _conn.Send(new JsonObject { ["type"] = "planet-mobs", ["mobs"] = mobs });
    }

    /// <summary>
    /// Mindustry fire on SS14 mobs standing there: <c>[id, kind, amount]</c>.
    /// </summary>
    private void HandlePlanetMobDamage(JsonObject message)
    {
        if (!_planetSynced || message["hits"] is not JsonArray hits)
            return;

        var scale = DamageScale;
        foreach (var node in hits)
        {
            if (node is not JsonArray h || h.Count < 3 || !int.TryParse((string?) h[0], out var netId)
                || (string?) h[1] is not { } kind || (float?) h[2] is not { } amount
                || !float.IsFinite(amount) || amount <= 0f || amount > 100000f
                || !FromMindustryDamage.TryGetValue(kind, out var shares)
                || !TryGetEntity(new NetEntity(netId), out var found) || found is not { } mob || TerminatingOrDeleted(mob))
                continue;

            var damage = new DamageSpecifier();
            foreach (var (type, share) in shares)
                damage.DamageDict[type] = FixedPoint2.New(amount * share * scale);
            _damageable.TryChangeDamage(mob, damage);
        }
    }
}
