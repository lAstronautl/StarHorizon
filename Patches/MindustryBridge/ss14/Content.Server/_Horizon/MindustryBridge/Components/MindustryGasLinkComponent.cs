namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// An SS14 canister on the planet, wrenched onto a connector port, joined to the Mindustry conduits around it there:
/// the bridge evens out how full the two sides are, for the gases in the bridge table.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryGasLinkComponent : Component
{
}
