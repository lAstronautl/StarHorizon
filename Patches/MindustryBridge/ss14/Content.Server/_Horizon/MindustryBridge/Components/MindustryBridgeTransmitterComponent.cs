namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// Sends the items delivered onto its tile to the core of the connected Mindustry server.
/// Items that aren't in the bridge table, or arrive while the bridge is down, stay on the floor.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryBridgeTransmitterComponent : Component
{
}
