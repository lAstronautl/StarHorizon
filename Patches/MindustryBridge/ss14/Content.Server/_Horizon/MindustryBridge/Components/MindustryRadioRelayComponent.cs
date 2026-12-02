namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// The bridge's radio: an unseen handheld radio on the Mindustry frequency. What is said into a handheld radio on that
/// frequency goes to Mindustry's chat, and Mindustry's chat comes out of every handheld radio tuned to it.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryRadioRelayComponent : Component
{
}
