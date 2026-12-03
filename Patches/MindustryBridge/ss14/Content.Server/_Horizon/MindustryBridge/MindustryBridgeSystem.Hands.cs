using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Server._Horizon.MindustryBridge.Components;
using Content.Server.Popups;
using Content.Shared._Horizon.MindustryBridge;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Item;
using Content.Shared.Stacks;
using Robust.Shared.Containers;
using Robust.Shared.Map;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// Things in hands across the rift.
/// <list type="bullet">
/// <item>An SS14 player clicks a Mindustry building (its proxy) with an empty hand to take from it: one item off a
/// conveyor, or the fullest stack out of a container, vault, core or factory. Clicking it with something puts it
/// there.</item>
/// <item>A Mindustry drone taps an SS14 thing lying in the rift to pick it up, and puts it on its own conveyors like
/// any item it carries.</item>
/// </list>
/// Things with a Mindustry counterpart (copper, lead...) become that item. Others travel as a parcel: Mindustry has a
/// fixed set of parcel slots, each its own item, drawn by Mindustry clients with the thing's SS14 sprite; the thing
/// itself waits here, keyed by slot, until its parcel comes back to SS14.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly SharedHandsSystem _hands = default!;
    [Dependency] private readonly SharedContainerSystem _container = default!;
    [Dependency] private readonly PopupSystem _popup = default!;

    public const string ParcelPrefix = "horizon-bridge-ss14-parcel-";
    public const int ParcelSlots = 64;

    /// <summary>
    /// Most items taken out of a Mindustry building at once.
    /// </summary>
    public const int MaxTake = 30;

    /// <summary>
    /// Most loose things listed in one scene.
    /// </summary>
    public const int MaxLoose = 200;

    private static readonly TimeSpan HandRequestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Each proxy's Mindustry building origin tile (relative to the rift), for multi-tile blocks too.
    /// </summary>
    private readonly Dictionary<EntityUid, Vector2i> _proxyOrigin = new();

    private sealed record HandRequest(bool Put, EntityUid User, EntityUid? Held, DateTime Sent);

    private long _nextHandRequest = 1;
    private readonly Dictionary<long, HandRequest> _handRequests = new();

    /// <summary>
    /// Things Mindustry drones picked up, by pick request, so leftovers can be put back where they lay.
    /// </summary>
    private readonly Dictionary<long, EntityCoordinates> _pickedFrom = new();

    /// <summary>
    /// Things waiting here while their parcel is in Mindustry, by parcel slot.
    /// </summary>
    private readonly Dictionary<int, EntityUid> _parcels = new();

    private EntityUid? _storage;
    private const string ParcelContainer = "mindustry_parcels";
    private const string TransitContainer = "mindustry_transit";

    private void InitializeHands()
    {
        SubscribeLocalEvent<MindustryRiftProxyComponent, InteractHandEvent>(OnProxyInteractHand);
        SubscribeLocalEvent<MindustryRiftProxyComponent, InteractUsingEvent>(OnProxyInteractUsing);
    }

    public static int? ParcelSlot(string item)
    {
        if (!item.StartsWith(ParcelPrefix) || !int.TryParse(item.AsSpan(ParcelPrefix.Length), out var slot)
            || slot is < 0 or >= ParcelSlots)
            return null;
        return slot;
    }

    /// <summary>
    /// Things waiting for their parcel to come back, by slot.
    /// </summary>
    public IReadOnlyDictionary<int, EntityUid> Parcels => _parcels;

    #region Storage

    private BaseContainer StorageContainer(string id)
    {
        if (_storage == null || TerminatingOrDeleted(_storage.Value))
            _storage = Spawn(null, MapCoordinates.Nullspace);
        return _container.EnsureContainer<Container>(_storage.Value, id);
    }

    private void Store(EntityUid thing, string container)
    {
        _container.TryRemoveFromContainer(thing, true);
        _container.Insert(thing, StorageContainer(container), force: true);
    }

    /// <summary>
    /// Takes a thing out of storage to a place, and into the user's hand if there is one.
    /// </summary>
    private void Unstore(EntityUid thing, string container, EntityCoordinates where, EntityUid? user)
    {
        _container.Remove(thing, StorageContainer(container), destination: where, force: true);
        if (user != null && !TerminatingOrDeleted(user.Value))
            _hands.PickupOrDrop(user.Value, thing, checkActionBlocker: false);
    }

    private void ReleaseParcel(int slot, EntityCoordinates where, EntityUid? user)
    {
        if (!_parcels.Remove(slot, out var thing) || TerminatingOrDeleted(thing))
            return;
        Unstore(thing, ParcelContainer, where, user);
    }

    /// <summary>
    /// A thing whose parcel is gone in Mindustry (its world was loaded anew, the server restarted, or its slot was
    /// filled again): it comes back out here, to the ground by the planet's outpost (the middle of the square) or by
    /// the rift, rather than wait for a parcel that won't come.
    /// </summary>
    private void ReturnStranded(EntityUid thing)
    {
        if (TerminatingOrDeleted(thing))
            return;

        EntityCoordinates? where = null;
        if (_planetSynced && _planetMap != null && PlanetAnchor(_planetOrigin + new Vector2i(_planetSize / 2, _planetSize / 2)) is { } anchor)
            where = _map.GridTileToLocal(anchor.Grid, anchor.Comp, anchor.Indices);
        else if (FindRift() is { } rift)
            where = rift.Comp2.Coordinates;

        if (where is not { } at)
            return; // nowhere to put it yet: it waits in storage
        foreach (var (slot, waiting) in _parcels.ToArray())
        {
            if (waiting == thing)
                _parcels.Remove(slot);
        }

        _container.TryRemoveFromContainer(thing, true);
        _transform.SetCoordinates(thing, at);
    }

    /// <summary>
    /// Mindustry lost its parcels (<c>parcels-reset</c>, or a new Mindustry session): their things come back here.
    /// </summary>
    private void ReturnAllParcels()
    {
        foreach (var thing in _parcels.Values.ToArray())
            ReturnStranded(thing);
    }

    private void HandleIncomingParcel(long id, int slot)
    {
        if (!_parcels.ContainsKey(slot))
        {
            // Nothing waits for this parcel (this server restarted since); it arrives empty.
            Remember(id);
            Reply("ack", id);
            return;
        }

        if (FindReceiver(1) is not { } receiver)
        {
            Reply("nack", id, "no_receiver");
            return;
        }

        receiver.Comp.Queue.Add((ParcelPrefix + slot, 1));
        Remember(id);
        Reply("ack", id);
    }

    #endregion

    #region SS14 players at Mindustry buildings

    /// <summary>
    /// Where a Mindustry building stands, for take and put: in the rift (tiles from its anchor) or on the planet
    /// (tiles of the square, <c>space</c> <c>planet</c>).
    /// </summary>
    private bool TryOrigin(EntityUid proxy, out Vector2i origin, out string? space)
    {
        space = null;
        if (_proxyOrigin.TryGetValue(proxy, out origin) && _proxies.ContainsValue(proxy))
            return true;
        space = PlanetSpace;
        return _planetProxyOrigin.TryGetValue(proxy, out origin) && _planetProxies.ContainsValue(proxy);
    }

    private const string PlanetSpace = "planet";

    private void OnProxyInteractHand(EntityUid uid, MindustryRiftProxyComponent comp, InteractHandEvent args)
    {
        if (args.Handled || !TryOrigin(uid, out var origin, out var space))
            return;

        // A door opens or shuts under a hand; there is nothing in it to take.
        if (TryToggleMindustryDoor(uid))
        {
            args.Handled = true;
            return;
        }

        args.Handled = true;
        if (!Connected || _conn == null)
        {
            _popup.PopupEntity(Loc.GetString("mindustry-rift-no-link"), uid, args.User);
            return;
        }

        var id = _nextHandRequest++;
        _handRequests[id] = new HandRequest(false, args.User, null, DateTime.UtcNow);
        var take = new JsonObject { ["type"] = "take", ["id"] = id, ["x"] = origin.X, ["y"] = origin.Y, ["max"] = MaxTake };
        if (space != null)
            take["space"] = space;
        _conn.Send(take);
    }

    private void OnProxyInteractUsing(EntityUid uid, MindustryRiftProxyComponent comp, InteractUsingEvent args)
    {
        if (args.Handled || !TryOrigin(uid, out var origin, out var space) || !HasComp<ItemComponent>(args.Used))
            return;

        args.Handled = true;
        if (!Connected || _conn == null)
        {
            _popup.PopupEntity(Loc.GetString("mindustry-rift-no-link"), uid, args.User);
            return;
        }

        // A crowbar or a welder is work on the building, not something to put in it.
        if (TryProxyTool(uid, comp, args))
            return;

        var message = new JsonObject { ["type"] = "put", ["x"] = origin.X, ["y"] = origin.Y };
        if (space != null)
            message["space"] = space;
        if (TryComp<StackComponent>(args.Used, out var stack) && _toMindustry.TryGetValue(stack.StackTypeId, out var item))
        {
            message["item"] = item;
            message["amount"] = stack.Count;
        }
        else
        {
            // No Mindustry item for it: it goes as a parcel that looks like it.
            message["item"] = "ss14-parcel";
            message["amount"] = 1;
            message["layers"] = LayersJson(_visuals.Layers(args.Used) ?? new());
        }

        var id = _nextHandRequest++;
        message["id"] = id;
        // Held aside until Mindustry answers, so it can't be used twice meanwhile.
        Store(args.Used, TransitContainer);
        _handRequests[id] = new HandRequest(true, args.User, args.Used, DateTime.UtcNow);
        _conn.Send(message);
    }

    private void HandleTaken(JsonObject message)
    {
        if ((long?) message["id"] is not { } id || !_handRequests.Remove(id, out var request) || request.Put)
            return;

        var item = (string?) message["item"] ?? "";
        var amount = (int?) message["amount"] ?? 0;
        var user = request.User;
        if (amount <= 0 || TerminatingOrDeleted(user))
        {
            if (!TerminatingOrDeleted(user))
                _popup.PopupEntity(Loc.GetString("mindustry-rift-take-nothing"), user, user);
            return;
        }

        var where = Transform(user).Coordinates;
        if (ParcelSlot(item) is { } slot)
        {
            ReleaseParcel(slot, where, user);
            return;
        }

        if (!_toStack.TryGetValue(item, out var stackType) || !_proto.TryIndex<StackPrototype>(stackType, out var stackProto))
            return;

        var spawned = _stack.SpawnMultiple(stackProto.Spawn, amount, where);
        if (spawned.Count > 0)
            _hands.PickupOrDrop(user, spawned[0], checkActionBlocker: false);
    }

    private void HandlePutResult(JsonObject message)
    {
        if (TryFinishBeltPut(message))
            return;
        if ((long?) message["id"] is not { } id || !_handRequests.Remove(id, out var request) || !request.Put
            || request.Held is not { } held || TerminatingOrDeleted(held))
            return;

        var accepted = (int?) message["accepted"] ?? 0;
        var slot = (int?) message["slot"] ?? -1;
        FinishPut(request, held, accepted, slot);
    }

    private void FinishPut(HandRequest request, EntityUid held, int accepted, int slot)
    {
        // Back to the player, or to the rift if they're gone.
        var where = !TerminatingOrDeleted(request.User) ? Transform(request.User).Coordinates
            : FindRift() is { } rift ? rift.Comp2.Coordinates : Transform(_storage!.Value).Coordinates;

        if (TryComp<StackComponent>(held, out var stack) && _toMindustry.ContainsKey(stack.StackTypeId))
        {
            if (accepted >= stack.Count)
            {
                QueueDel(held);
                return;
            }

            _stack.SetCount(held, stack.Count - Math.Max(0, accepted), stack);
            Unstore(held, TransitContainer, where, request.User);
            if (accepted <= 0)
                _popup.PopupEntity(Loc.GetString("mindustry-rift-put-refused"), request.User, request.User);
            return;
        }

        if (accepted > 0 && slot is >= 0 and < ParcelSlots)
        {
            _container.Remove(held, StorageContainer(TransitContainer), reparent: false, force: true);
            if (_parcels.Remove(slot, out var stale))
                ReturnStranded(stale);
            _parcels[slot] = held;
            _container.Insert(held, StorageContainer(ParcelContainer), force: true);
            return;
        }

        Unstore(held, TransitContainer, where, request.User);
        _popup.PopupEntity(Loc.GetString("mindustry-rift-put-refused"), request.User, request.User);
    }

    private void UpdateHandRequests()
    {
        if (_handRequests.Count == 0)
            return;

        var now = DateTime.UtcNow;
        foreach (var (id, request) in _handRequests.ToArray())
        {
            if (now - request.Sent < HandRequestTimeout && Connected)
                continue;

            _handRequests.Remove(id);
            // No answer: whatever was being put goes back to the player.
            if (request.Put && request.Held is { } held && !TerminatingOrDeleted(held))
                FinishPut(request, held, 0, -1);
        }
    }

    #endregion

    #region Mindustry drones at SS14 things

    /// <summary>
    /// Loose SS14 things in the rift for the scene: <c>[id, x, y, layers]</c>, position in tiles from the anchor.
    /// </summary>
    private JsonArray LooseItemsJson()
    {
        var list = new JsonArray();
        if (FindRift() is not { } rift || rift.Comp2.GridUid is not { } grid)
            return list;

        var origin = rift.Comp2.LocalPosition;
        var rangeX = rift.Comp1.HalfWidth + 0.5f;
        var rangeY = rift.Comp1.HalfHeight + 0.5f;
        var query = EntityQueryEnumerator<ItemComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform) && list.Count < MaxLoose)
        {
            if (xform.ParentUid != grid || xform.Anchored)
                continue;

            var offset = xform.LocalPosition - origin;
            if (offset.X < -rangeX || offset.X > rangeX - 1f || MathF.Abs(offset.Y) > rangeY)
                continue;

            if (_visuals.Layers(uid) is not { } layers)
                continue;

            var json = LayersJson(layers);
            if (json.Count == 0)
                continue;

            list.Add(new JsonArray(GetNetEntity(uid).Id.ToString(), MathF.Round(offset.X, 2), MathF.Round(offset.Y, 2), json));
        }

        return list;
    }

    /// <summary>
    /// A drone wants a loose thing. Mapped stacks go as their Mindustry item, as much as the drone can carry; other
    /// things go whole into the parcel slot Mindustry offered.
    /// </summary>
    private void HandlePick(JsonObject message)
    {
        if ((long?) message["id"] is not { } id || _conn == null)
            return;

        var reply = new JsonObject { ["type"] = "picked", ["id"] = id, ["item"] = "", ["amount"] = 0 };
        var space = (int?) message["space"] ?? 0;
        var slot = (int?) message["slot"] ?? -1;
        var holding = (string?) message["holding"] ?? "";

        if (int.TryParse((string?) message["entity"], out var netId)
            && TryGetEntity(new NetEntity(netId), out var found) && found is { } thing
            && ((string?) message["where"] == PlanetSpace ? IsLooseOnPlanet(thing) : IsLooseInRift(thing)) && space > 0)
        {
            var where = Transform(thing).Coordinates;
            if (TryComp<StackComponent>(thing, out var stack) && _toMindustry.TryGetValue(stack.StackTypeId, out var item))
            {
                if (holding == "" || holding == item)
                {
                    var amount = Math.Min(stack.Count, space);
                    if (amount >= stack.Count)
                        QueueDel(thing);
                    else
                        _stack.SetCount(thing, stack.Count - amount, stack);
                    reply["item"] = item;
                    reply["amount"] = amount;
                    _pickedFrom[id] = where;
                }
            }
            else if (holding == "" && slot is >= 0 and < ParcelSlots && !_parcels.ContainsKey(slot))
            {
                reply["item"] = ParcelPrefix + slot;
                reply["amount"] = 1;
                reply["layers"] = LayersJson(_visuals.Layers(thing) ?? new());
                _parcels[slot] = thing;
                Store(thing, ParcelContainer);
                _pickedFrom[id] = where;
            }
        }

        _conn.Send(reply);
        while (_pickedFrom.Count > SeenCapacity)
            _pickedFrom.Remove(_pickedFrom.Keys.First());
    }

    private bool IsLooseInRift(EntityUid thing)
    {
        if (TerminatingOrDeleted(thing) || !HasComp<ItemComponent>(thing) || FindRift() is not { } rift)
            return false;

        var xform = Transform(thing);
        if (xform.Anchored || xform.ParentUid != rift.Comp2.GridUid)
            return false;

        var offset = xform.LocalPosition - rift.Comp2.LocalPosition;
        return offset.X >= -rift.Comp1.HalfWidth - 0.5f && offset.X <= rift.Comp1.HalfWidth - 0.5f
               && MathF.Abs(offset.Y) <= rift.Comp1.HalfHeight + 0.5f;
    }

    /// <summary>
    /// A thing lying on the planet square (on its ground or on a grid standing there), not in anything.
    /// </summary>
    private bool IsLooseOnPlanet(EntityUid thing)
    {
        if (TerminatingOrDeleted(thing) || !HasComp<ItemComponent>(thing) || PlanetLink is not { } link)
            return false;

        var xform = Transform(thing);
        if (xform.Anchored || xform.MapUid != link.Map || xform.GridUid is not { } grid || xform.ParentUid != grid)
            return false;

        var pos = _transform.GetWorldPosition(xform) - (Vector2) link.Origin;
        return pos.X >= 0 && pos.Y >= 0 && pos.X < link.Size && pos.Y < link.Size;
    }

    /// <summary>
    /// The drone couldn't take all it was given: the rest goes back where it lay.
    /// </summary>
    private void HandlePickRefund(JsonObject message)
    {
        if ((long?) message["id"] is not { } id || !_pickedFrom.Remove(id, out var where))
            return;

        var item = (string?) message["item"] ?? "";
        var amount = (int?) message["amount"] ?? 0;
        if (ParcelSlot(item) is { } slot)
        {
            ReleaseParcel(slot, where, null);
            return;
        }

        if (amount > 0 && _toStack.TryGetValue(item, out var stackType) && _proto.TryIndex<StackPrototype>(stackType, out var proto))
            _stack.SpawnMultiple(proto.Spawn, amount, where);
    }

    #endregion
}
