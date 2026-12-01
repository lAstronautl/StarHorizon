namespace Content.Server._Horizon.MindustryBridge.Components;

/// <summary>
/// The SS14 anchor of the rift. A north-south line runs along the west edge of its tile: west of it is
/// SS14's own world, east of it SS14 players see the Mindustry world drawn in Mindustry's sprites, and
/// Mindustry players see SS14's west half drawn in SS14's sprites. Same layout around the Mindustry anchor.
/// </summary>
[RegisterComponent, Access(typeof(MindustryBridgeSystem))]
public sealed partial class MindustryRiftComponent : Component
{
    /// <summary>
    /// Columns on each side of the line.
    /// </summary>
    [DataField]
    public int HalfWidth = 10;

    /// <summary>
    /// Rows above and below the anchor.
    /// </summary>
    [DataField]
    public int HalfHeight = 8;
}
