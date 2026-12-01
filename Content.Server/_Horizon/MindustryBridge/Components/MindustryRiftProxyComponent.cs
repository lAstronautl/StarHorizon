namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// A structure the bridge placed in the rift to stand in for one built in Mindustry. Only the bridge removes it;
/// if a player takes it apart, it comes back with the next rift snapshot while the Mindustry original stands.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryRiftProxyComponent : Component
{
    [ViewVariables]
    public string Kind = "";

    [ViewVariables]
    public int Rotation;
}
