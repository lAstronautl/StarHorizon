using Content.Shared.Chemistry.Reagent;
using Content.Shared.Mining;
using Content.Shared.Stacks;
using Robust.Shared.Prototypes;

namespace Content.Shared._Horizon.MindustryBridge;

/// <summary>
/// Which Mindustry item is which SS14 stack for the Mindustry bridge. One unit on one side is one unit
/// on the other. Items missing from the table don't cross the bridge.
/// </summary>
[Prototype("mindustryBridgeItems")]
public sealed partial class MindustryBridgeItemsPrototype : IPrototype
{
    public const string Default = "Default";

    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <summary>
    /// Mindustry item name (as in Mindustry's <c>Items</c>, e.g. <c>copper</c>) → SS14 stack type.
    /// </summary>
    [DataField(required: true)]
    public Dictionary<string, ProtoId<StackPrototype>> Items = new();

    /// <summary>
    /// SS14 stack type → Mindustry item, one way: SS14 materials that become that Mindustry item when they cross
    /// (and come back as the item's own SS14 stack from <see cref="Items"/>).
    /// </summary>
    [DataField]
    public Dictionary<ProtoId<StackPrototype>, string> FromSs14 = new();

    /// <summary>
    /// SS14 ore → what a rock holding it is on the Mindustry map: a wall its units mine for <see cref="MindustryBridgeOre.Item"/>,
    /// until <see cref="MindustryBridgeOre.Amount"/> of it is taken and the vein is spent in both games. Rocks with other
    /// ores are plain rock there.
    /// </summary>
    [DataField]
    public Dictionary<ProtoId<OrePrototype>, MindustryBridgeOre> Ores = new();

    /// <summary>
    /// Mindustry liquid name → SS14 reagent, for liquid links on the planet. One unit is one unit.
    /// </summary>
    [DataField]
    public Dictionary<string, ProtoId<ReagentPrototype>> Liquids = new();

    /// <summary>
    /// Mindustry gas (a liquid there) → SS14 gas, for gas links on the planet. One unit is one mole.
    /// </summary>
    [DataField]
    public Dictionary<string, Content.Shared.Atmos.Gas> Gases = new();
}

[DataDefinition]
public sealed partial class MindustryBridgeOre
{
    /// <summary>
    /// The Mindustry item mined from the rock.
    /// </summary>
    [DataField(required: true)]
    public string Item = "";

    /// <summary>
    /// How much of it one rock gives before its vein is spent.
    /// </summary>
    [DataField]
    public int Amount = 30;
}
