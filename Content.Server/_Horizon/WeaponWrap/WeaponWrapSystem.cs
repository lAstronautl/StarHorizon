using System.Linq;
using Content.Shared._Horizon.WeaponWrap;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Horizon.WeaponWrap;

public sealed class WeaponWrapSystem : SharedWeaponWrapSystem
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly IRobustRandom _random = default!;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RandomWeaponWrapComponent, MapInitEvent>(OnRandomMapInit);
    }

    private void OnRandomMapInit(Entity<RandomWeaponWrapComponent> ent, ref MapInitEvent args)
    {
        if (_random.Prob(ent.Comp.Chance))
        {
            ProtoId<WeaponWrapPrototype>? wrap = ent.Comp.Wraps.Count > 0
                ? _random.Pick(ent.Comp.Wraps)
                : _random.Pick(_proto.EnumeratePrototypes<WeaponWrapPrototype>().ToList()).ID;

            SetWrap(ent, wrap, ent.Comp.Removable);
        }

        RemCompDeferred<RandomWeaponWrapComponent>(ent);
    }
}
