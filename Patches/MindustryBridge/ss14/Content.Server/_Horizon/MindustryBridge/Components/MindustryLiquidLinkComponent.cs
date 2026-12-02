namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// An SS14 tank on the planet joined to the Mindustry conduits around it there: the bridge evens out how full the two
/// sides are, for the liquids in the bridge table.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryLiquidLinkComponent : Component
{
}
