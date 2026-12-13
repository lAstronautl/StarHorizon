namespace Content.Shared.Procedural.PostGeneration;

/// <summary>
/// Turns the generated dungeon into an abandoned wreck using the same pass as the <c>decaygrid</c> admin command:
/// hull craters open to space, rusted walls, broken machines and computers, cut cables, cracked windows, junk.
/// Run it last, after walls, doors and furnishing exist.
/// </summary>
public sealed partial class DecayDunGen : IDunGenLayer
{
    /// <summary>
    /// Multiplier on every chance/count/radius of the decay (0.5 = light wear, 1 = default, 2 = wrecked).
    /// </summary>
    [DataField]
    public float Intensity = 1f;

    /// <summary>
    /// Random intensity spread: the actual intensity is picked in [Intensity - Spread, Intensity + Spread].
    /// </summary>
    [DataField]
    public float Spread;

    /// <summary>
    /// Fixed number of crater epicenters. Null = random 2-4 scaled by intensity, 0 = no hull breaches.
    /// </summary>
    [DataField]
    public int? Epicenters;

    /// <summary>
    /// Bite a grazing asteroid out of one side of the hull.
    /// </summary>
    [DataField]
    public bool Asteroid = true;

    /// <summary>
    /// Crater epicenters land on the hull, not anywhere in the bounding box (shaped stations are mostly empty box).
    /// </summary>
    [DataField]
    public bool EpicentersOnFloor = true;

    /// <summary>
    /// Crater cores blow out walls and windows too, so breaches are real holes in the hull.
    /// </summary>
    [DataField]
    public bool BreachWalls = true;

    /// <summary>
    /// Chance for the layer to run at all.
    /// </summary>
    [DataField]
    public float Chance = 1f;
}
