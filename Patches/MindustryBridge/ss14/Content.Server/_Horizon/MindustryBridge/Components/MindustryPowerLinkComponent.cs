namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// An SS14 battery on the planet joined to the Mindustry power grid it stands in there: the bridge evens out the
/// charge of the two, so power runs from whichever side has more to spare.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryPowerLinkComponent : Component
{
}
