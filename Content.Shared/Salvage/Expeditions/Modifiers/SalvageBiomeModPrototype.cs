using Content.Shared.Parallax.Biomes;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom.Prototype;

namespace Content.Shared.Salvage.Expeditions.Modifiers;

/// <summary>
/// Affects the biome to be used for salvage.
/// </summary>
[Prototype]
public sealed partial class SalvageBiomeModPrototype  : IPrototype, ISalvageMod
{
    [IdDataField] public string ID { get; private set; } = default!;

    [DataField("desc")] public LocId Description { get; private set; } = string.Empty;

    /// <summary>
    /// Cost for difficulty modifiers.
    /// </summary>
    [DataField("cost")]
    public float Cost { get; private set; } = 0f;

    /// <summary>
    /// Is weather allowed to apply to this biome.
    /// </summary>
    [DataField("weather")]
    public bool Weather = true;

    /// <summary>
    /// Planet biome. Horizon: leave it out for open space (no planet, no map atmosphere/gravity/light); the expedition
    /// then builds its dungeon on its own grid floating in space (derelict stations).
    /// </summary>
    [DataField("biome", customTypeSerializer:typeof(PrototypeIdSerializer<BiomeTemplatePrototype>))]
    public string? BiomePrototype;

    [DataField("difficulties")]
    public List<string>? Difficulties { get; private set; }

    [DataField("minDuration")]
    public int? MinDuration { get; private set; }

    [DataField("maxDuration")]
    public int? MaxDuration { get; private set; }
}
