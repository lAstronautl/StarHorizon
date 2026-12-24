using Content.Shared._Horizon.Traits;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.FixedPoint;
using Content.Shared.Mobs;

namespace Content.Server._Horizon.Traits;

/// <summary>
/// Adds passive damage / regeneration on top of whatever <see cref="PassiveDamageComponent"/> the mob already has.
/// Most species get this component from their prototype, so adding it through the trait "components" list is a no-op.
/// </summary>
public sealed partial class ModifyPassiveDamage : BaseTraitEffect
{
    /// <summary>
    /// Damage (negative = healing) applied per interval, summed with the existing one.
    /// </summary>
    [DataField]
    public DamageSpecifier Damage = new();

    /// <summary>
    /// The component's cap is raised to at least this value. 0 leaves it untouched.
    /// </summary>
    [DataField]
    public FixedPoint2 DamageCap = 0;

    [DataField]
    public List<MobState> AllowedStates = new() { MobState.Alive };

    public override void DoEffect(EntityUid uid, IEntityManager entMan)
    {
        var existed = entMan.HasComponent<PassiveDamageComponent>(uid);
        var comp = entMan.EnsureComponent<PassiveDamageComponent>(uid);

        comp.Damage = comp.Damage + Damage;

        // Cap 0 means "disabled", so for an existing component only raise a cap that is actually limiting.
        if (!existed || (comp.DamageCap != 0 && DamageCap > comp.DamageCap))
            comp.DamageCap = DamageCap;

        foreach (var state in AllowedStates)
        {
            if (!comp.AllowedStates.Contains(state))
                comp.AllowedStates.Add(state);
        }
    }
}
