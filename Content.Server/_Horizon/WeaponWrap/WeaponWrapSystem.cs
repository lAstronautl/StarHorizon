using System.Linq;
using Content.Shared._Horizon.WeaponWrap;
using Content.Shared.Weapons.Ranged.Events;
using Content.Shared.Wieldable;
using Content.Shared.Wieldable.Components;
using Robust.Shared.Audio.Systems;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Horizon.WeaponWrap;

public sealed class WeaponWrapSystem : SharedWeaponWrapSystem
{
    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly SharedAudioSystem _audio = default!;
    [Dependency] private readonly SharedWieldableSystem _wieldable = default!;

    /// <summary>
    /// Оружие → играющая музыка двуручного хвата.
    /// </summary>
    private readonly Dictionary<EntityUid, EntityUid> _music = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RandomWeaponWrapComponent, MapInitEvent>(OnRandomMapInit);

        SubscribeLocalEvent<WeaponWrapComponent, AmmoShotEvent>(OnAmmoShot);
        SubscribeLocalEvent<WeaponWrapComponent, ItemWieldedEvent>(OnWielded);
        SubscribeLocalEvent<WeaponWrapComponent, ItemUnwieldedEvent>(OnUnwielded);
        SubscribeLocalEvent<WeaponWrapComponent, ComponentShutdown>(OnShutdown);
    }

    private void OnRandomMapInit(Entity<RandomWeaponWrapComponent> ent, ref MapInitEvent args)
    {
        if (_random.Prob(ent.Comp.Chance))
        {
            ProtoId<WeaponWrapPrototype>? wrap = ent.Comp.Wraps.Count > 0
                ? _random.Pick(ent.Comp.Wraps)
                : _random.Pick(_proto.EnumeratePrototypes<WeaponWrapPrototype>().Where(p => p.RandomPick).ToList()).ID;

            SetWrap(ent, wrap, ent.Comp.Removable);
        }

        RemCompDeferred<RandomWeaponWrapComponent>(ent);
    }

    /// <summary>
    /// Снаряды оружия с особой обёрткой получают её спрайт и радужный след.
    /// </summary>
    private void OnAmmoShot(Entity<WeaponWrapComponent> ent, ref AmmoShotEvent args)
    {
        if (ent.Comp.Wrap is not { } id || !_proto.Resolve(id, out var wrap) ||
            wrap.ProjectileSprite == null && !wrap.RainbowTrail)
            return;

        foreach (var projectile in args.FiredProjectiles)
        {
            var trail = EnsureComp<RainbowTrailComponent>(projectile);
            trail.Sprite = wrap.ProjectileSprite;
            trail.State = wrap.ProjectileStates.Count > 0 ? _random.Pick(wrap.ProjectileStates) : wrap.ProjectileState;
            trail.Trail = wrap.RainbowTrail;
            trail.TrailSprite = wrap.TrailSprite;
            trail.TrailState = wrap.TrailState;
            Dirty(projectile, trail);
        }
    }

    private void OnWielded(Entity<WeaponWrapComponent> ent, ref ItemWieldedEvent args)
    {
        StopMusic(ent);
        if (ent.Comp.Wrap is not { } id || !_proto.Resolve(id, out var wrap) || wrap.WieldMusic == null)
            return;

        var stream = _audio.PlayPvs(wrap.WieldMusic, ent, wrap.WieldMusic.Params.WithLoop(true));
        if (stream != null)
            _music[ent] = stream.Value.Entity;
    }

    private void OnUnwielded(Entity<WeaponWrapComponent> ent, ref ItemUnwieldedEvent args)
    {
        StopMusic(ent);
    }

    private void OnShutdown(Entity<WeaponWrapComponent> ent, ref ComponentShutdown args)
    {
        StopMusic(ent);
    }

    /// <summary>
    /// Обёртке с музыкой нужен двуручный хват: если у оружия его нет, он добавляется и снимается вместе с обёрткой.
    /// </summary>
    protected override void OnWrapChanged(Entity<WeaponWrapComponent> ent)
    {
        StopMusic(ent);

        WeaponWrapPrototype? wrap = null;
        if (ent.Comp.Wrap is { } id)
            _proto.Resolve(id, out wrap);

        if (wrap?.WieldMusic != null)
        {
            if (!HasComp<WieldableComponent>(ent))
            {
                AddComp<WieldableComponent>(ent);
                ent.Comp.AddedWieldable = true;
            }

            // Обёртку нанесли на оружие, которое уже держат двумя руками.
            if (TryComp<WieldableComponent>(ent, out var wieldable) && wieldable.Wielded)
            {
                var stream = _audio.PlayPvs(wrap.WieldMusic, ent, wrap.WieldMusic.Params.WithLoop(true));
                if (stream != null)
                    _music[ent] = stream.Value.Entity;
            }

            return;
        }

        if (!ent.Comp.AddedWieldable)
            return;

        ent.Comp.AddedWieldable = false;
        if (TryComp<WieldableComponent>(ent, out var added))
        {
            if (added.Wielded)
                _wieldable.TryUnwield(ent, added, Transform(ent).ParentUid, force: true);
            RemComp<WieldableComponent>(ent);
        }
    }

    private void StopMusic(EntityUid uid)
    {
        if (_music.Remove(uid, out var stream))
            _audio.Stop(stream);
    }
}
