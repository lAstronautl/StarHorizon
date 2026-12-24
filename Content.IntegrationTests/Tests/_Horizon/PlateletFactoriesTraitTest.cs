#nullable enable
using Content.Server._Horizon.Traits;
using Content.Shared.Damage;
using Content.Shared.Damage.Components;
using Content.Shared.FixedPoint;
using Content.Shared.Traits;
using Robust.Shared.GameObjects;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Horizon;

/// <summary>
/// The "Регенерация" (PlateletFactories) trait must actually make a mob heal faster.
/// Regression: humanoids already carry a PassiveDamage component from their species prototype, and the trait used to
/// add its own PassiveDamage with removeExisting = false, so the trait silently did nothing.
/// </summary>
[TestFixture]
public sealed class PlateletFactoriesTraitTest
{
    private const string TraitId = "PlateletFactories";
    private const string Mob = "MobHuman";

    /// <summary>
    /// Applies the trait the same way TraitSystem does after a player spawns.
    /// </summary>
    private static void ApplyTrait(IEntityManager entMan, IPrototypeManager protoMan, EntityUid mob)
    {
        var trait = protoMan.Index<TraitPrototype>(TraitId);

        foreach (var effect in trait.Effects)
        {
            effect.DoEffect(mob, entMan);
        }

        if (trait.Components != null)
            entMan.AddComponents(mob, trait.Components, false);
    }

    [Test]
    public async Task TraitUsesEffectThatStacksOnExistingPassiveDamage()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var protoMan = server.ProtoMan;

        await server.WaitAssertion(() =>
        {
            var trait = protoMan.Index<TraitPrototype>(TraitId);

            Assert.That(trait.Effects.OfType<ModifyPassiveDamage>().Any(), Is.True,
                $"{TraitId} must use {nameof(ModifyPassiveDamage)}: a plain PassiveDamage component is ignored on mobs that already have one.");

            Assert.That(trait.Components?.ContainsKey("PassiveDamage") ?? false, Is.False,
                $"{TraitId} must not add PassiveDamage via components, it would be skipped on species that already have it.");
        });

        await pair.CleanReturnAsync();
    }

    [Test]
    public async Task TraitHealsMoreThanBaseline()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var map = await pair.CreateTestMap();

        var entMan = server.EntMan;
        var protoMan = server.ProtoMan;
        var damageable = server.System<DamageableSystem>();

        EntityUid baseline = default;
        EntityUid trait = default;

        var damage = new DamageSpecifier();
        damage.DamageDict["Blunt"] = FixedPoint2.New(10);
        damage.DamageDict["Heat"] = FixedPoint2.New(10);
        damage.DamageDict["Poison"] = FixedPoint2.New(10);

        await server.WaitAssertion(() =>
        {
            baseline = entMan.Spawn(Mob, map.MapCoords);
            trait = entMan.Spawn(Mob, map.MapCoords);

            // The species prototype already has PassiveDamage - this is exactly what broke the trait.
            Assert.That(entMan.HasComponent<PassiveDamageComponent>(trait), Is.True);

            ApplyTrait(entMan, protoMan, trait);

            damageable.TryChangeDamage(baseline, damage, ignoreResistances: true);
            damageable.TryChangeDamage(trait, damage, ignoreResistances: true);

            Assert.That(entMan.GetComponent<DamageableComponent>(baseline).TotalDamage, Is.EqualTo(FixedPoint2.New(30)));
            Assert.That(entMan.GetComponent<DamageableComponent>(trait).TotalDamage, Is.EqualTo(FixedPoint2.New(30)));
        });

        // PassiveDamage ticks once per second.
        await pair.RunSeconds(20);

        await server.WaitAssertion(() =>
        {
            var baselineDamage = entMan.GetComponent<DamageableComponent>(baseline);
            var traitDamage = entMan.GetComponent<DamageableComponent>(trait);

            Assert.Multiple(() =>
            {
                Assert.That(traitDamage.TotalDamage, Is.LessThan(baselineDamage.TotalDamage),
                    "A mob with the regeneration trait must heal more than one without it.");

                // Species regen does not touch Poison, so any Poison healing comes from the trait.
                Assert.That(baselineDamage.Damage.DamageDict["Poison"], Is.EqualTo(FixedPoint2.New(10)));
                Assert.That(traitDamage.Damage.DamageDict["Poison"], Is.LessThan(FixedPoint2.New(10)),
                    "The trait must heal Toxin damage.");

                Assert.That(traitDamage.Damage.DamageDict["Blunt"], Is.LessThan(baselineDamage.Damage.DamageDict["Blunt"]),
                    "The trait must stack on top of the species Brute regeneration, not be ignored.");
            });
        });

        await pair.CleanReturnAsync();
    }
}
