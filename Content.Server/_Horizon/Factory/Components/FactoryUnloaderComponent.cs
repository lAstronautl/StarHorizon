namespace Content.Server._Horizon.Factory.Components;

/// <summary>
/// Mindustry's unloader: pulls items out of the storage behind it (a crate, a locker, an ore drill's
/// hopper, a collector) and drops them on the tile it faces, usually a conveyor.
/// </summary>
[RegisterComponent, Access(typeof(FactorySystem))]
public sealed partial class FactoryUnloaderComponent : Component
{
    /// <summary>
    /// Seconds between two pulled items (whole stacks).
    /// </summary>
    [DataField]
    public float Interval = 1f;

    [DataField]
    public int MaxOutputPile = 4;

    /// <summary>
    /// Only pull items with this stack type or prototype id; null pulls anything.
    /// Picked in game with an alt-verb from the kinds currently in the source.
    /// </summary>
    [DataField]
    public string? Filter;

    [ViewVariables]
    public float Progress;
}
