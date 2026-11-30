namespace Content.Server._Horizon.Factory.Components;

/// <summary>
/// Mindustry's core/vault as an end point of a line: items delivered onto its tile are put
/// into its own storage, where players take them out by hand.
/// </summary>
[RegisterComponent, Access(typeof(FactorySystem))]
public sealed partial class FactoryCollectorComponent : Component
{
}
