using Robust.Shared.Audio;
using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.Factory.Components;

/// <summary>
/// A production block in the spirit of Mindustry's crafters: it pulls items that a conveyor
/// (or a player) delivers onto its tile into an internal buffer, runs the first recipe whose
/// inputs are buffered, and drops the result on the tile it faces, usually onto another conveyor.
/// </summary>
[RegisterComponent, Access(typeof(FactorySystem))]
public sealed partial class FactoryCrafterComponent : Component
{
    [DataField(required: true)]
    public List<FactoryRecipe> Recipes = new();

    /// <summary>
    /// How many crafts worth of each input the buffer may hold.
    /// </summary>
    [DataField]
    public int BufferCrafts = 10;

    /// <summary>
    /// The machine pauses while this many items already lie on its output tile.
    /// </summary>
    [DataField]
    public int MaxOutputPile = 8;

    [DataField]
    public SoundSpecifier? CraftSound = new SoundPathSpecifier("/Audio/Machines/machine_vend.ogg");

    /// <summary>
    /// Index in <see cref="Recipes"/> the machine is locked to, or null to run any recipe
    /// whose inputs are present. Picked in game with an alt-verb.
    /// </summary>
    [DataField]
    public int? SelectedRecipe;

    /// <summary>
    /// Buffered inputs, keyed by stack type id or entity prototype id.
    /// </summary>
    [ViewVariables]
    public Dictionary<string, int> Buffer = new();

    /// <summary>
    /// Index in <see cref="Recipes"/> of the craft in progress.
    /// </summary>
    [ViewVariables]
    public int? ActiveRecipe;

    /// <summary>
    /// Seconds of powered work done on the active craft.
    /// </summary>
    [ViewVariables]
    public float Progress;

    /// <summary>
    /// Index the next recipe search starts from, so one recipe can't starve the others.
    /// </summary>
    [ViewVariables]
    public int NextRecipe;
}

[DataDefinition]
public sealed partial class FactoryRecipe
{
    /// <summary>
    /// Inputs per craft: a stack type id (Steel, SteelOre, ...) or an entity prototype id, and the amount.
    /// </summary>
    [DataField(required: true)]
    public Dictionary<string, int> Inputs = new();

    /// <summary>
    /// What one craft makes. A stackable entity is spawned as a stack of <see cref="Amount"/>.
    /// </summary>
    [DataField(required: true)]
    public EntProtoId Output;

    [DataField]
    public int Amount = 1;

    /// <summary>
    /// Seconds of powered work per craft.
    /// </summary>
    [DataField]
    public float Time = 2f;
}
