using System.Linq;
using System.Text.Json.Nodes;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Mobs.Components;
using Robust.Shared.Physics.Events;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Mindustry doors on the planet, for SS14's crew. Mindustry says how each door stands (<c>door</c> or
/// <c>door-open</c> in <c>planet-builds</c>); a shut one is a wall here, an open one a stand-in anyone walks through.
/// A hand on one opens or shuts it (<c>door {x, y, space, open}</c>); NanoTrasen crew walking into a shut one (or
/// standing pressed against it) have it opened, as Mindustry's own side has its doors opened, and it shuts again once nobody stands in it. Whether it moves is
/// Mindustry's: a door with a unit in it doesn't shut.
/// </summary>
public sealed partial class MindustryBridgeSystem
{

    private const string MindustryDoorShut = "door", MindustryDoorOpen = "door-open";
    private const string ProxyOpenDoorPrototype = "MindustryRiftOpenDoor";
    private static readonly TimeSpan DoorAskInterval = TimeSpan.FromSeconds(1), DoorShutAfter = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Mindustry doors on the planet by their own tile: whether each is open.
    /// </summary>
    private readonly Dictionary<Vector2i, bool> _mindustryDoors = new();

    /// <summary>
    /// When we last asked each door to move, and the doors crew had opened (to shut them behind them).
    /// </summary>
    private readonly Dictionary<Vector2i, DateTime> _doorAsked = new();
    private readonly Dictionary<Vector2i, DateTime> _doorsOpenedForCrew = new();

    private void InitializeDoors()
    {
        SubscribeLocalEvent<MindustryRiftProxyComponent, StartCollideEvent>(OnProxyBumped);
    }

    private string PlanetProxyPrototype(string kind, Vector2i origin)
    {
        if (kind == "conveyor")
            return ProxyConveyorPrototype;
        return _mindustryDoors.TryGetValue(origin, out var open) && open ? ProxyOpenDoorPrototype : ProxyBlockPrototype;
    }

    /// <summary>
    /// The Mindustry door a planet stand-in is part of, if it is one.
    /// </summary>
    private bool TryMindustryDoor(EntityUid proxy, out Vector2i origin, out bool open)
    {
        open = false;
        return _planetProxyOrigin.TryGetValue(proxy, out origin) && _planetProxies.ContainsValue(proxy)
            && _mindustryDoors.TryGetValue(origin, out open);
    }

    private void AskDoor(Vector2i origin, bool open)
    {
        if (!Connected || _conn == null)
            return;
        var now = DateTime.UtcNow;
        if (_doorAsked.TryGetValue(origin, out var last) && now - last < DoorAskInterval)
            return;
        _doorAsked[origin] = now;
        _conn.Send(new JsonObject { ["type"] = "door", ["x"] = origin.X, ["y"] = origin.Y, ["space"] = PlanetSpace, ["open"] = open });
    }

    /// <summary>
    /// A hand on a Mindustry door: it opens or shuts. False if the stand-in isn't a door.
    /// </summary>
    private bool TryToggleMindustryDoor(EntityUid proxy)
    {
        if (!TryMindustryDoor(proxy, out var origin, out var open))
            return false;
        _doorsOpenedForCrew.Remove(origin);
        _doorAsked.Remove(origin);
        AskDoor(origin, !open);
        return true;
    }

    private void OnProxyBumped(EntityUid uid, MindustryRiftProxyComponent comp, ref StartCollideEvent args)
    {
        if (!TryMindustryDoor(uid, out var origin, out var open) || open || !HasComp<MobStateComponent>(args.OtherEntity)
            || !_faction.IsMember(args.OtherEntity, NanoTrasenFaction))
            return;
        AskDoor(origin, true);
        _doorsOpenedForCrew[origin] = DateTime.UtcNow;
    }

    /// <summary>
    /// How close to a shut door's middle NanoTrasen crew must come to have it opened: pressed against it.
    /// </summary>
    private const float DoorReach = 0.95f;

    /// <summary>
    /// Every half second: opens the shut doors NanoTrasen crew stand pressed against, and shuts the ones they walked
    /// through once nobody stands in them.
    /// </summary>
    private void UpdateMindustryDoors()
    {
        foreach (var (proxy, origin) in _planetProxyOrigin)
        {
            if (!_mindustryDoors.TryGetValue(origin, out var isOpen) || isOpen || TerminatingOrDeleted(proxy))
                continue;
            foreach (var mob in _lookup.GetEntitiesInRange<MobStateComponent>(Transform(proxy).Coordinates, DoorReach))
            {
                if (!_faction.IsMember(mob.Owner, NanoTrasenFaction))
                    continue;
                AskDoor(origin, true);
                _doorsOpenedForCrew[origin] = DateTime.UtcNow;
                break;
            }
        }

        if (_doorsOpenedForCrew.Count == 0)
            return;
        var now = DateTime.UtcNow;
        foreach (var (origin, since) in _doorsOpenedForCrew.ToArray())
        {
            if (!_mindustryDoors.TryGetValue(origin, out var open))
            {
                _doorsOpenedForCrew.Remove(origin);
                continue;
            }
            if (!open || now - since < DoorShutAfter)
                continue;

            var occupied = _planetProxyOrigin.Where(kv => kv.Value == origin && !TerminatingOrDeleted(kv.Key))
                .Any(kv => _lookup.GetEntitiesInRange<MobStateComponent>(Transform(kv.Key).Coordinates, 0.9f).Count > 0);
            if (occupied)
                continue;
            AskDoor(origin, false);
            _doorsOpenedForCrew.Remove(origin);
        }
    }
}
