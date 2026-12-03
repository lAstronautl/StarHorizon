using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using Content.Shared.Materials;
using Content.Shared.Stacks;
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.MindustryBridge;

/// <summary>
/// SS14 machines with a material store (lathes, ore processors...) on the planet, fed straight from Mindustry's belts,
/// unloaders and drones (<c>machine</c> cells). Each half second Mindustry is told which of its items each machine takes
/// now, by what the item is made of, whether the machine is powered and whether it has room (<c>planet-machines {machines: [[x, y, [items]]]}</c>);
/// what goes in comes here (<c>planet-feed {feeds: [[x, y, item, amount]]}</c>) and is put into the machine as the
/// SS14 thing it stands for. What doesn't fit after all is left by the machine, never lost.
/// </summary>
public sealed partial class MindustryBridgeSystem
{
    private const string MachineKind = "machine";

    /// <summary>
    /// For tests: an item of the bridge table not in the given list, or null.
    /// </summary>
    public static string? DefaultItemsNotIn(IReadOnlyCollection<string> items)
    {
        foreach (var item in new[] { "pyratite", "phase-fabric", "coal", "sand", "scrap", "surge-alloy" })
        {
            if (!items.Contains(item))
                return item;
        }
        return null;
    }
    private string? _lastPlanetMachines;

    /// <summary>
    /// What one Mindustry item is made of, by its SS14 thing: material → amount.
    /// </summary>
    private Dictionary<string, int>? CompositionOf(string item)
    {
        if (!_toStack.TryGetValue(item, out var stackType) || !_proto.TryIndex<StackPrototype>(stackType, out var stack)
            || !_proto.TryIndex<EntityPrototype>(stack.Spawn, out var spawn)
            || !spawn.TryGetComponent(out PhysicalCompositionComponent? composition, EntityManager.ComponentFactory))
            return null;
        // A composition is per unit of a stack: one Mindustry item is one unit.
        return composition.MaterialComposition;
    }

    private bool MachineTakes(EntityUid uid, MaterialStorageComponent storage, string item)
    {
        // An unpowered machine takes nothing in SS14 either.
        if (TryComp<Content.Server.Power.Components.ApcPowerReceiverComponent>(uid, out var power) && !power.Powered)
            return false;
        if (CompositionOf(item) is not { Count: > 0 } composition)
            return false;
        return composition.All(kv => _materials.CanChangeMaterialAmount(uid, kv.Key, kv.Value, storage))
               && _materials.CanTakeVolume(uid, composition.Values.Sum(), storage);
    }

    private EntityUid? MachineAt(int x, int y)
    {
        if (x < 0 || y < 0 || x >= _planetSize || y >= _planetSize || _planetKinds.Length != _planetSize * _planetSize
            || _planetKinds[y * _planetSize + x] != MachineKind)
            return null;
        foreach (var (_, thing) in PlanetCell(_planetOrigin + new Vector2i(x, y)).All)
        {
            if (thing is { } uid && HasComp<MaterialStorageComponent>(uid))
                return uid;
        }
        return null;
    }

    private void SendPlanetMachines()
    {
        if (_conn == null || PlanetLink is not { } link)
            return;

        var machines = new JsonArray();
        for (var i = 0; i < _planetKinds.Length; i++)
        {
            if (_planetKinds[i] != MachineKind || MachineAt(i % link.Size, i / link.Size) is not { } uid
                || !TryComp(uid, out MaterialStorageComponent? storage))
                continue;
            var takes = _toStack.Keys.Where(item => MachineTakes(uid, storage, item)).OrderBy(i2 => i2).Select(i2 => (JsonNode) i2).ToArray();
            machines.Add(new JsonArray(i % link.Size, i / link.Size, new JsonArray(takes)));
        }

        var text = machines.ToJsonString();
        if (text == _lastPlanetMachines)
            return;
        _lastPlanetMachines = text;
        _conn.Send(new JsonObject { ["type"] = "planet-machines", ["machines"] = machines });
    }

    private void HandlePlanetFeed(JsonObject message)
    {
        if (!_planetSynced || message["feeds"] is not JsonArray feeds)
            return;

        var hand = RadioRelay;
        _meta.SetEntityName(hand, "Mindustry");
        foreach (var (x, y, item, amount) in StoreEntries(feeds))
        {
            if (!_toStack.TryGetValue(item, out var stackType) || !_proto.TryIndex<StackPrototype>(stackType, out var stackProto))
                continue;
            // Where the machine is, or the cell itself if it went meanwhile: the items land there either way.
            var machine = MachineAt(x, y);
            var where = machine is { } m ? Transform(m).Coordinates
                : PlanetAnchor(_planetOrigin + new Vector2i(x, y)) is { } anchor ? _map.GridTileToLocal(anchor.Grid, anchor.Comp, anchor.Indices) : default;
            if (!where.IsValid(EntityManager))
                continue;

            foreach (var thing in _stack.SpawnMultiple(stackProto.Spawn, amount, where))
            {
                if (machine is { } target)
                    _materials.TryInsertMaterialEntity(hand, thing, target);
            }
        }
    }
}
