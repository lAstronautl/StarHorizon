using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared.Conveyor;
using Content.Shared.Item;
using Content.Shared.Stacks;
using Robust.Shared.Map;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// SS14 belts running into Mindustry buildings on the planet. A running SS14 conveyor whose front faces a Mindustry
/// building's stand-in hands it the things that reach its front edge, one at a time per building, as a player's hand
/// would (<c>put</c> with <c>space: planet</c>): an item by the table, anything else as a parcel. What the building
/// won't take stays on the belt, and that building isn't asked again for a second, as a full Mindustry building
/// blocks a belt.
/// The other way needs nothing of its own: a Mindustry belt ending on open ground puts its items down there
/// (<c>planet-drop</c>), and an SS14 conveyor on that tile carries them on.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly EntityLookupSystem _lookup = default!;

    private const float BeltInterval = 0.2f;
    private static readonly TimeSpan BeltRefusedPause = TimeSpan.FromSeconds(1);

    private float _beltAccumulator;

    private sealed record BeltPut(EntityUid Thing, EntityCoordinates From, EntityUid Proxy, DateTime Sent);

    private readonly Dictionary<long, BeltPut> _beltPuts = new();
    private readonly Dictionary<EntityUid, DateTime> _beltPaused = new();
    private readonly HashSet<EntityUid> _beltBusy = new();

    private void UpdateBelts(float frameTime)
    {
        _beltAccumulator += frameTime;
        if (_beltAccumulator < BeltInterval)
            return;
        _beltAccumulator = 0f;

        var now = DateTime.UtcNow;
        foreach (var (id, put) in _beltPuts.ToArray())
        {
            // No answer: it goes back on the belt.
            if (now - put.Sent >= HandRequestTimeout || !Connected)
                FinishBeltPut(id, 0, -1);
        }

        if (!Connected || _conn == null || PlanetLink is not { } link || _planetProxies.Count == 0)
            return;

        var query = EntityQueryEnumerator<ConveyorComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var conveyor, out var xform))
        {
            if (xform.MapUid != link.Map || !xform.Anchored || conveyor.State == ConveyorState.Off || !conveyor.Powered)
                continue;

            var (pos, rot) = _transform.GetWorldPositionRotation(xform);
            rot += conveyor.Angle;
            if (conveyor.State == ConveyorState.Reverse)
                rot += MathF.PI;
            var dir = rot.ToWorldVec();
            var front = pos + dir;
            var frontTile = new Vector2i((int) MathF.Floor(front.X), (int) MathF.Floor(front.Y));
            if (!_planetProxies.TryGetValue(frontTile, out var proxy) || _beltBusy.Contains(proxy)
                || (_beltPaused.TryGetValue(proxy, out var until) && until > now)
                || !_planetProxyOrigin.TryGetValue(proxy, out var origin))
                continue;

            foreach (var thing in _lookup.GetEntitiesInRange(new MapCoordinates(pos, xform.MapID), 0.6f, LookupFlags.Dynamic | LookupFlags.Sundries))
            {
                if (!HasComp<ItemComponent>(thing) || IsOurs(thing))
                    continue;
                var thingXform = Transform(thing);
                if (thingXform.Anchored || thingXform.GridUid is not { } grid || thingXform.ParentUid != grid
                    || Vector2.Dot(_transform.GetWorldPosition(thingXform) - pos, dir) < 0.15f)
                    continue;

                SendBeltPut(thing, proxy, origin);
                break;
            }
        }
    }

    private void SendBeltPut(EntityUid thing, EntityUid proxy, Vector2i origin)
    {
        var message = new JsonObject { ["type"] = "put", ["x"] = origin.X, ["y"] = origin.Y, ["space"] = PlanetSpace };
        if (TryComp<StackComponent>(thing, out var stack) && _toMindustry.TryGetValue(stack.StackTypeId, out var item))
        {
            message["item"] = item;
            message["amount"] = stack.Count;
        }
        else
        {
            message["item"] = "ss14-parcel";
            message["amount"] = 1;
            message["layers"] = LayersJson(_visuals.Layers(thing) ?? new());
        }

        var id = _nextHandRequest++;
        message["id"] = id;
        var from = Transform(thing).Coordinates;
        // Off the belt until Mindustry answers, so it isn't sent twice.
        Store(thing, TransitContainer);
        _beltPuts[id] = new BeltPut(thing, from, proxy, DateTime.UtcNow);
        _beltBusy.Add(proxy);
        _conn!.Send(message);
    }

    /// <summary>
    /// Mindustry's answer to a belt's put; false if it wasn't one.
    /// </summary>
    private bool TryFinishBeltPut(JsonObject message)
    {
        if ((long?) message["id"] is not { } id || !_beltPuts.ContainsKey(id))
            return false;
        FinishBeltPut(id, (int?) message["accepted"] ?? 0, (int?) message["slot"] ?? -1);
        return true;
    }

    private void FinishBeltPut(long id, int accepted, int slot)
    {
        if (!_beltPuts.Remove(id, out var put))
            return;
        _beltBusy.Remove(put.Proxy);
        if (accepted <= 0)
            _beltPaused[put.Proxy] = DateTime.UtcNow + BeltRefusedPause;

        var thing = put.Thing;
        if (TerminatingOrDeleted(thing))
            return;

        if (TryComp<StackComponent>(thing, out var stack) && _toMindustry.ContainsKey(stack.StackTypeId))
        {
            if (accepted >= stack.Count)
            {
                QueueDel(thing);
                return;
            }

            _stack.SetCount(thing, stack.Count - Math.Max(0, accepted), stack);
            Unstore(thing, TransitContainer, put.From, null);
            return;
        }

        if (accepted > 0 && slot is >= 0 and < ParcelSlots)
        {
            _container.Remove(thing, StorageContainer(TransitContainer), reparent: false, force: true);
            if (_parcels.Remove(slot, out var stale) && !TerminatingOrDeleted(stale))
                QueueDel(stale);
            _parcels[slot] = thing;
            _container.Insert(thing, StorageContainer(ParcelContainer), force: true);
            return;
        }

        Unstore(thing, TransitContainer, put.From, null);
    }
}
