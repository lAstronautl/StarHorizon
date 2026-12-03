using System.Text.Json.Nodes;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Electrocution;
using Content.Server.Temperature.Systems;
using Content.Shared.Atmos.Components;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Fire, water, shock and cold between the games, on the planet.
/// <list type="bullet">
/// <item>Statuses Mindustry's weapons put on the units standing for SS14 mobs come here
/// (<c>planet-mob-status {mobs: [[id, [status]]]}</c>): <c>burning</c> or <c>melting</c> sets the mob alight,
/// <c>wet</c> puts it out, <c>shocked</c> gives it a shock, <c>freezing</c> chills it.</item>
/// <item>A Mindustry unit's stand-in set alight here (an incendiary round, a flamethrower, a burning crewman) burns
/// there: <c>planet-unit-status {units: [[id, ["burning"]]]}</c>. The stand-in itself takes no harm from the fire; the
/// burn is the unit's, in Mindustry.</item>
/// </list>
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly FlammableSystem _flammable = default!;
    [Dependency] private readonly ElectrocutionSystem _electrocution = default!;
    [Dependency] private readonly TemperatureSystem _temperature = default!;

    private const int ShockDamage = 5;
    private const float ChillHeat = -3000f;
    private static readonly TimeSpan StatusResend = TimeSpan.FromSeconds(1);

    private readonly Dictionary<int, DateTime> _unitBurnSent = new();

    private void HandlePlanetMobStatus(JsonObject message)
    {
        if (!_planetSynced || message["mobs"] is not JsonArray mobs)
            return;

        foreach (var node in mobs)
        {
            if (node is not JsonArray m || m.Count < 2 || !int.TryParse((string?) m[0], out var netId) || m[1] is not JsonArray statuses
                || !TryGetEntity(new NetEntity(netId), out var found) || found is not { } mob || TerminatingOrDeleted(mob))
                continue;

            foreach (var status in statuses)
            {
                switch ((string?) status)
                {
                    case "burning":
                    case "melting":
                        if (TryComp(mob, out FlammableComponent? flammable))
                            _flammable.AdjustFireStacks(mob, 1f, flammable, ignite: true);
                        break;
                    case "wet":
                        if (TryComp(mob, out FlammableComponent? wet) && wet.OnFire)
                            _flammable.Extinguish(mob, wet);
                        break;
                    case "shocked":
                        _electrocution.TryDoElectrocution(mob, null, ShockDamage, TimeSpan.FromSeconds(1), true, ignoreInsulation: true);
                        break;
                    case "freezing":
                        _temperature.ChangeHeat(mob, ChillHeat, true);
                        break;
                }
            }
        }
    }

    /// <summary>
    /// The Mindustry units whose stand-ins are on fire here burn there.
    /// </summary>
    private void SendUnitStatuses()
    {
        if (_conn == null)
            return;
        var now = DateTime.UtcNow;
        var units = new JsonArray();
        foreach (var (id, mirror) in _unitMirrors)
        {
            if (TerminatingOrDeleted(mirror) || !TryComp(mirror, out FlammableComponent? flammable) || !flammable.OnFire
                || _unitBurnSent.TryGetValue(id, out var last) && now - last < StatusResend)
                continue;
            _unitBurnSent[id] = now;
            units.Add(new JsonArray(id, new JsonArray("burning")));
        }

        if (units.Count > 0)
            _conn.Send(new JsonObject { ["type"] = "planet-unit-status", ["units"] = units });
    }
}
