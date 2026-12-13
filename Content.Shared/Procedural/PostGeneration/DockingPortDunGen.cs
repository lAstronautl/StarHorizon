using Content.Shared.Maps;
using Robust.Shared.Prototypes;

namespace Content.Shared.Procedural.PostGeneration;

/// <summary>
/// Builds docking ports on the hull: where a 3-wide corridor ends at the hull, a pair of docks sticks out into
/// space. Each dock is an inner airlock with a docking airlock in front of it, the two docks are split by a wall,
/// like the docking arms of stations. Run it after the boundary walls and before furnishing and decay.
/// </summary>
public sealed partial class DockingPortDunGen : IDunGenLayer
{
    /// <summary>
    /// Amount of dock pairs (if the hull has enough suitable spots).
    /// </summary>
    [DataField]
    public int MinCount = 1;

    [DataField]
    public int MaxCount = 3;

    /// <summary>
    /// Minimum distance in tiles between two dock pairs.
    /// </summary>
    [DataField]
    public int Spacing = 10;

    /// <summary>
    /// Docking airlock on the outer end, turned to face space.
    /// </summary>
    [DataField]
    public EntProtoId Dock = "AirlockShuttle";

    /// <summary>
    /// Airlock between the dock and the corridor.
    /// </summary>
    [DataField]
    public EntProtoId Airlock = "AirlockExternal";

    [DataField]
    public EntProtoId Wall = "WallSolid";

    [DataField]
    public ProtoId<ContentTileDefinition> Tile = "FloorSteel";

    /// <summary>
    /// Free space needed in front of a dock, so a ship can actually come alongside.
    /// </summary>
    [DataField]
    public int Clearance = 4;
}
