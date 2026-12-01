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
}
