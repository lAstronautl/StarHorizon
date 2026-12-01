using Robust.Shared.Prototypes;

namespace Content.Server._Horizon.Factory.Components;

/// <summary>
/// Mindustry's item turret: it is loaded with items (from a conveyor pointed at it, or by hand), and each item
/// becomes a number of shots of the projectile that item makes. The shots live in the entity's
/// <c>BasicEntityAmmoProvider</c>, so the regular turret AI and gun code fire them.
/// One kind of ammo is loaded at a time; another kind is taken once the turret has run dry.
/// </summary>
[RegisterComponent, Access(typeof(FactorySystem))]
public sealed partial class FactoryItemTurretComponent : Component
{
    /// <summary>
    /// Accepted ammo, keyed by stack type id or entity prototype id.
    /// </summary>
    [DataField(required: true)]
    public Dictionary<string, FactoryTurretAmmo> Ammo = new();

    /// <summary>
    /// Most shots the turret holds. Keep it equal to the ammo provider's capacity.
    /// </summary>
    [DataField]
    public int MaxShots = 60;
}

[DataDefinition]
public sealed partial class FactoryTurretAmmo
{
    [DataField(required: true)]
    public EntProtoId Projectile;

    /// <summary>
    /// Shots one item gives (Mindustry's ammo multiplier).
    /// </summary>
    [DataField]
    public int Shots = 2;
}
