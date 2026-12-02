using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Damage;
using Content.Shared.FixedPoint;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Shots across the rift. A Mindustry shot that hits the stand-in of an SS14 structure damages the structure here,
/// with the damage type the shot's kind calls for; an SS14 projectile or blow that hits the stand-in of a Mindustry
/// building damages the building there, in the rift and on the planet alike. Stand-ins themselves never wear down: each game keeps its own structures'
/// health and decides when they break. Amounts are scaled by <see cref="MindustryBridgeCVars.DamageScale"/>.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly DamageableSystem _damageable = default!;

    /// <summary>
    /// SS14 damage for each kind of Mindustry shot, as shares of the shot's damage.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string Type, float Share)[]> FromMindustryDamage =
        new Dictionary<string, (string, float)[]>
        {
            ["pierce"] = new[] { ("Piercing", 1f) },
            ["heat"] = new[] { ("Heat", 1f) },
            ["shock"] = new[] { ("Shock", 1f) },
            ["blast"] = new[] { ("Blunt", 0.5f), ("Structural", 0.5f) },
            ["blunt"] = new[] { ("Blunt", 1f) },
        };

    /// <summary>
    /// How much each SS14 damage type counts against a Mindustry building; types not listed count once.
    /// Structural damage is made for breaking buildings, so it counts double.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, float> ToMindustryWeight = new Dictionary<string, float>
    {
        ["Structural"] = 2f,
        ["Poison"] = 0f, ["Radiation"] = 0f, ["Asphyxiation"] = 0f, ["Bloodloss"] = 0f, ["Cellular"] = 0f,
        ["Genetic"] = 0f, ["Caustic"] = 0.5f, ["Cold"] = 0.5f,
    };

    /// <summary>
    /// Damage on Mindustry stand-ins since the last flush, by the Mindustry building's tile from the rift.
    /// </summary>
    private readonly Dictionary<Vector2i, float> _outgoingDamage = new();

    /// <summary>
    /// The same for Mindustry buildings on the planet, by the building's own tile there.
    /// </summary>
    private readonly Dictionary<Vector2i, float> _outgoingPlanetDamage = new();

    private bool _resettingDamage;

    private void InitializeDamage()
    {
        SubscribeLocalEvent<MindustryRiftProxyComponent, DamageChangedEvent>(OnProxyDamaged);
    }

    private float DamageScale => _cfg.GetCVar(MindustryBridgeCVars.DamageScale);

    private void OnProxyDamaged(EntityUid uid, MindustryRiftProxyComponent comp, DamageChangedEvent args)
    {
        if (_resettingDamage || UnitMirrorDamaged(uid, args))
            return;
        if (!args.DamageIncreased || args.DamageDelta is not { } delta || !TryOrigin(uid, out var origin, out var space))
            return;

        var total = 0f;
        foreach (var (type, value) in delta.DamageDict)
        {
            if (value > FixedPoint2.Zero)
                total += value.Float() * ToMindustryWeight.GetValueOrDefault(type, 1f);
        }

        // The stand-in doesn't wear down; the building over there does.
        _resettingDamage = true;
        try
        {
            _damageable.SetAllDamage(uid, args.Damageable, FixedPoint2.Zero);
        }
        finally
        {
            _resettingDamage = false;
        }

        total *= DamageScale;
        if (total <= 0f || !Connected)
            return;
        var outgoing = space == null ? _outgoingDamage : _outgoingPlanetDamage;
        outgoing[origin] = outgoing.GetValueOrDefault(origin) + total;
    }

    /// <summary>
    /// Sends the gathered damage on Mindustry stand-ins: <c>damage {hits: [[x, y, amount]]}</c> for the rift,
    /// <c>planet-building-damage</c> the same way for the planet.
    /// </summary>
    private void FlushDamage()
    {
        FlushDamage(_outgoingDamage, "damage");
        FlushDamage(_outgoingPlanetDamage, "planet-building-damage");
    }

    private void FlushDamage(Dictionary<Vector2i, float> outgoing, string type)
    {
        if (outgoing.Count == 0)
            return;

        if (Connected && _conn != null)
        {
            var hits = new JsonArray();
            foreach (var (tile, amount) in outgoing)
                hits.Add(new JsonArray(tile.X, tile.Y, MathF.Round(amount, 2)));
            _conn.Send(new JsonObject { ["type"] = type, ["hits"] = hits });
        }

        outgoing.Clear();
    }

    /// <summary>
    /// Mindustry shots that hit stand-ins of SS14 structures: <c>[x, y, kind, amount]</c>, tiles from the rift.
    /// </summary>
    private void HandleDamage(JsonObject message)
    {
        if (message["hits"] is not JsonArray hits || !TryGetRift(out var rift, out var gridUid, out var grid, out var center))
            return;

        var scale = DamageScale;
        foreach (var node in hits)
        {
            if (node is not JsonArray h || h.Count < 4 || (int?) h[0] is not { } x || (int?) h[1] is not { } y
                || (string?) h[2] is not { } kind || (float?) h[3] is not { } amount
                || !float.IsFinite(amount) || amount <= 0f || amount > 100000f
                || x < -rift.Comp1.HalfWidth || x >= rift.Comp1.HalfWidth || Math.Abs(y) > rift.Comp1.HalfHeight
                || !FromMindustryDamage.TryGetValue(kind, out var shares))
                continue;

            var damage = new DamageSpecifier();
            foreach (var (type, share) in shares)
                damage.DamageDict[type] = FixedPoint2.New(amount * share * scale);

            var anchored = _map.GetAnchoredEntitiesEnumerator(gridUid, grid, center + new Vector2i(x, y));
            while (anchored.MoveNext(out var ent))
            {
                if (Describe(ent.Value) is null)
                    continue;
                _damageable.TryChangeDamage(ent.Value, damage);
                break;
            }
        }
    }
}
