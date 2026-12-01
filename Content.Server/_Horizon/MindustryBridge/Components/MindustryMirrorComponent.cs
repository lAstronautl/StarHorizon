namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// An SS14 stand-in for a Mindustry player's unit. The bridge moves it; it has no collision and no will of its own.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryMirrorComponent : Component
{
    /// <summary>
    /// The Mindustry player this mirrors, as sent by the mod.
    /// </summary>
    [ViewVariables]
    public string RemoteId = "";
}
