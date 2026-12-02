using System.Numerics;
using System.Text.Json.Nodes;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Power links on the planet (<see cref="MindustryPowerLinkComponent"/>): an SS14 battery that stands in Mindustry as
/// a battery of its power grid (<c>power</c> cells). Each grid charges and drains its own side by its own rules; the
/// bridge only evens out the two charges.
/// <list type="number">
/// <item>Mindustry tells how full each one is there, twice a second: <c>planet-power {links: [[x, y, stored, capacity]]}</c>,
/// in Mindustry power units.</item>
/// <item>SS14 works out how much should move so both are equally full (no more than
/// <see cref="PowerLinkMaxWatts"/>), takes it from its battery or adds it there, and tells Mindustry:
/// <c>planet-power-move {moves: [[x, y, units]]}</c>, units going to Mindustry if positive.</item>
/// <item>What Mindustry can't take or give (its side changed meanwhile) comes back:
/// <c>planet-power-back {backs: [[x, y, units]]}</c>, and goes back into the battery here, so no energy is made
/// or lost on the way.</item>
/// </list>
/// A Mindustry power unit is <see cref="JoulesPerPowerUnit"/> joules: a combustion generator (60 units a second) is
/// 30 kW.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly BatterySystem _battery = default!;

    private const string PowerKind = "power";
    public const float JoulesPerPowerUnit = 500f;
    public const float PowerLinkMaxWatts = 200_000f;
    /// <summary>
    /// How often Mindustry reports, so how much one move may carry.
    /// </summary>
    private const float PowerInterval = 0.5f;

    /// <summary>
    /// The power link standing on a planet cell, if the cell is one.
    /// </summary>
    private Entity<BatteryComponent>? PowerLinkAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _planetSize || y >= _planetSize || _planetKinds.Length != _planetSize * _planetSize
            || _planetKinds[y * _planetSize + x] != PowerKind)
            return null;

        var (_, _, real, _) = PlanetCell(_planetOrigin + new Vector2i(x, y));
        return real is { } uid && HasComp<MindustryPowerLinkComponent>(uid) && TryComp(uid, out BatteryComponent? battery)
            ? (uid, battery)
            : null;
    }

    private void HandlePlanetPower(JsonObject message)
    {
        if (!_planetSynced || _conn == null || message["links"] is not JsonArray links)
            return;

        var moves = new JsonArray();
        foreach (var node in links)
        {
            if (node is not JsonArray l || l.Count < 4 || (int?) l[0] is not { } x || (int?) l[1] is not { } y
                || (float?) l[2] is not { } stored || (float?) l[3] is not { } capacity
                || !float.IsFinite(stored) || !float.IsFinite(capacity) || capacity <= 0f || capacity > 1e9f
                || stored < 0f || stored > capacity || PowerLinkAt(x, y) is not { } link)
                continue;

            var here = link.Comp.CurrentCharge;
            var max = link.Comp.MaxCharge;
            var thereJ = stored * JoulesPerPowerUnit;
            var capJ = capacity * JoulesPerPowerUnit;
            if (max <= 0f)
                continue;

            // Both equally full after the move: (here - t) / max = (there + t) / cap.
            var t = (here * capJ - thereJ * max) / (max + capJ);
            var limit = PowerLinkMaxWatts * PowerInterval;
            t = Math.Clamp(t, -limit, limit);
            t = Math.Clamp(t, -(max - here), here);       // what this side can give or hold
            t = Math.Clamp(t, -thereJ, capJ - thereJ);    // what that side can give or hold, as last reported
            if (MathF.Abs(t) < JoulesPerPowerUnit)
                continue;

            _battery.SetCharge(link, here - t, link.Comp);
            moves.Add(new JsonArray(x, y, MathF.Round(t / JoulesPerPowerUnit, 2)));
        }

        if (moves.Count > 0)
            _conn.Send(new JsonObject { ["type"] = "planet-power-move", ["moves"] = moves });
    }

    /// <summary>
    /// The part of a move Mindustry couldn't make: it goes back into the battery here.
    /// </summary>
    private void HandlePlanetPowerBack(JsonObject message)
    {
        if (!_planetSynced || message["backs"] is not JsonArray backs)
            return;

        foreach (var node in backs)
        {
            if (node is not JsonArray b || b.Count < 3 || (int?) b[0] is not { } x || (int?) b[1] is not { } y
                || (float?) b[2] is not { } units || !float.IsFinite(units) || MathF.Abs(units) > 1e7f
                || PowerLinkAt(x, y) is not { } link)
                continue;

            _battery.SetCharge(link, link.Comp.CurrentCharge + units * JoulesPerPowerUnit, link.Comp);
        }
    }
}
