namespace Content.Server._Horizon.Factory.Components;

/// <summary>
/// An automatic drill in the spirit of Mindustry's drills: it mines the ore veins in the rock around it
/// without breaking the rock and drops the ore on the tile it faces. More vein tiles of the dominant ore
/// mean faster mining.
/// </summary>
[RegisterComponent, Access(typeof(FactorySystem))]
public sealed partial class FactoryDrillComponent : Component
{
    /// <summary>
    /// Seconds per ore with a single vein in reach.
    /// </summary>
    [DataField]
    public float BaseTime = 8f;

    /// <summary>
    /// Shortest possible time per ore, however many veins are in reach.
    /// </summary>
    [DataField]
    public float MinTime = 1.5f;

    /// <summary>
    /// Reach in tiles around the drill (1 = the 8 neighbours).
    /// </summary>
    [DataField]
    public int Range = 1;

    [DataField]
    public int MaxOutputPile = 8;

    [ViewVariables]
    public float Progress;

    /// <summary>
    /// Seconds until the veins around the drill are scanned again.
    /// </summary>
    [ViewVariables]
    public float RescanIn;

    [ViewVariables]
    public string? CurrentOre;

    [ViewVariables]
    public int VeinCount;
}
