namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// The SS14 anchor of the rift: the square of tiles around it is shared tile for tile with the square around
/// the <c>ss14-rift</c> block in Mindustry. Structures built in it show up in the other game, and people and
/// drones in it are seen across.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryRiftComponent : Component
{
    /// <summary>
    /// Half size of the shared square, in tiles: it spans 2 * Radius + 1 tiles on each side.
    /// </summary>
    [DataField]
    public int Radius = 6;
}
