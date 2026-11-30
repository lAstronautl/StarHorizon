using Content.Shared.EntityTable;
using Robust.Shared.Prototypes;

namespace Content.Shared.Procedural.PostGeneration;

/// <summary>
/// Hangs wall lights along corridor walls every few tiles, turned to face into the corridor. Entries of
/// <see cref="Table"/> are rolled per light, so a mix of working, emergency and missing lights is possible.
/// </summary>
public sealed partial class CorridorLightsDunGen : IDunGenLayer
{
    [DataField(required: true)]
    public ProtoId<EntityTablePrototype> Table;

    /// <summary>
    /// Minimum distance (in tiles, square distance) between two lights.
    /// </summary>
    [DataField]
    public int Spacing = 7;

    /// <summary>
    /// Chance per chosen spot to actually get a light (the rest stay dark, as on an abandoned station).
    /// </summary>
    [DataField]
    public float Chance = 0.8f;
}
