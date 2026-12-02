using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared.Stacks;
using Content.Shared.Storage.Components;
using Content.Shared.Storage.EntitySystems;
using Robust.Shared.Map;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// SS14 lockers, closets and crates standing on the planet as storages for Mindustry's logistics (<c>storage</c>
/// cells). What they hold stays here: Mindustry is told what is inside them that it has an item for, and how much room
/// is left (<c>planet-stores</c>); its belts, players, unloaders and drones put in and take out
/// (<c>planet-store</c>), and the things go in and come out here.
/// Each <c>planet-store</c> is numbered, and <c>planet-stores</c> says up to which one it counts, so Mindustry can
/// add what it did since.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    [Dependency] private readonly SharedEntityStorageSystem _entityStorage = default!;

    private string? _lastPlanetStores;
    private long _storeSeq;

    /// <summary>
    /// The storage standing on a planet cell, if the cell is one.
    /// </summary>
    private Entity<EntityStorageComponent>? StorageAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _planetSize || y >= _planetSize || _planetKinds.Length != _planetSize * _planetSize
            || _planetKinds[y * _planetSize + x] != StorageKind)
            return null;

        var (_, _, real, _) = PlanetCell(_planetOrigin + new Vector2i(x, y));
        return real is { } uid && TryComp(uid, out EntityStorageComponent? storage) ? (uid, storage) : null;
    }

    /// <summary>
    /// What each storage on the planet holds: <c>planet-stores {seq, stores: [[x, y, free, {item: count}]]}</c>,
    /// sent when it changes. <c>free</c> is how many more things fit.
    /// </summary>
    private void SendPlanetStores()
    {
        if (_conn == null || PlanetLink is not { } link)
            return;

        var stores = new JsonArray();
        var query = EntityQueryEnumerator<EntityStorageComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var storage, out var xform))
        {
            if (xform.MapUid != link.Map || !xform.Anchored)
                continue;
            var pos = _transform.GetWorldPosition(xform) - (Vector2) link.Origin;
            var x = (int) MathF.Floor(pos.X);
            var y = (int) MathF.Floor(pos.Y);
            if (StorageAt(x, y) is not { } at || at.Owner != uid)
                continue;

            var counts = new SortedDictionary<string, int>();
            foreach (var inside in storage.Contents.ContainedEntities)
            {
                if (TryComp<StackComponent>(inside, out var stack) && _toMindustry.TryGetValue(stack.StackTypeId, out var item))
                    counts[item] = counts.GetValueOrDefault(item) + stack.Count;
            }

            var json = new JsonObject();
            foreach (var (item, count) in counts)
                json[item] = count;
            stores.Add(new JsonArray(x, y, Math.Max(0, storage.Capacity - storage.Contents.ContainedEntities.Count), json));
        }

        var text = stores.ToJsonString() + "|" + _storeSeq;
        if (text == _lastPlanetStores)
            return;
        _lastPlanetStores = text;
        _conn.Send(new JsonObject { ["type"] = "planet-stores", ["seq"] = _storeSeq, ["stores"] = stores });
    }

    /// <summary>
    /// Mindustry put into and took from storages on the planet:
    /// <c>planet-store {seq, puts: [[x, y, item, amount]], takes: [[x, y, item, amount]]}</c>. Puts go in as the things
    /// they stand for (a parcel as the very thing); what doesn't fit is left by the storage. Takes come out of the
    /// stacks inside.
    /// </summary>
    private void HandlePlanetStore(JsonObject message)
    {
        if (!_planetSynced)
            return;
        if ((long?) message["seq"] is { } seq && seq > _storeSeq)
            _storeSeq = seq;

        foreach (var (x, y, item, amount) in StoreEntries(message["puts"]))
        {
            if (StorageAt(x, y) is not { } storage)
                continue;
            var where = Transform(storage).Coordinates;

            var things = new List<EntityUid>();
            if (ParcelSlot(item) is { } slot)
            {
                if (_parcels.TryGetValue(slot, out var thing))
                {
                    ReleaseParcel(slot, where, null);
                    things.Add(thing);
                }
            }
            else if (_toStack.TryGetValue(item, out var stackType) && _proto.TryIndex<StackPrototype>(stackType, out var stackProto))
            {
                things.AddRange(_stack.SpawnMultiple(stackProto.Spawn, amount, where));
            }

            foreach (var thing in things)
            {
                if (!TerminatingOrDeleted(thing))
                    _entityStorage.Insert(thing, storage, storage.Comp);
            }
        }

        foreach (var (x, y, item, amount) in StoreEntries(message["takes"]))
        {
            if (StorageAt(x, y) is not { } storage)
                continue;

            var left = amount;
            foreach (var inside in storage.Comp.Contents.ContainedEntities.ToArray())
            {
                if (left <= 0)
                    break;
                if (!TryComp<StackComponent>(inside, out var stack) || !_toMindustry.TryGetValue(stack.StackTypeId, out var stackItem)
                    || stackItem != item)
                    continue;

                var taken = Math.Min(left, stack.Count);
                left -= taken;
                if (taken >= stack.Count)
                    QueueDel(inside);
                else
                    _stack.SetCount(inside, stack.Count - taken, stack);
            }
        }
    }

    private static IEnumerable<(int X, int Y, string Item, int Amount)> StoreEntries(JsonNode? node)
    {
        if (node is not JsonArray list)
            yield break;
        foreach (var e in list.Take(2000))
        {
            if (e is JsonArray a && a.Count >= 4 && (int?) a[0] is { } x && (int?) a[1] is { } y && (string?) a[2] is { } item
                && (int?) a[3] is { } amount && amount is > 0 and <= 10000)
                yield return (x, y, item, amount);
        }
    }
}
