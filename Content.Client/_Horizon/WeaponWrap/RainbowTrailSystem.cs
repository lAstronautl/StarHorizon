using System.Linq;
using System.Numerics;
using Content.Shared._Horizon.WeaponWrap;
using Robust.Client.GameObjects;
using Robust.Client.ResourceManagement;
using Robust.Shared.Map;
using Robust.Shared.Serialization.TypeSerializers.Implementations;
using Robust.Shared.Timing;

namespace Content.Client._Horizon.WeaponWrap;

/// <summary>
/// Снаряды особой обёртки: подменяет их спрайт и рисует за ними радужный след из гаснущих кусков.
/// Куски — клиентские сущности, сервер о них не знает.
/// </summary>
public sealed class RainbowTrailSystem : EntitySystem
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IResourceCache _resourceCache = default!;
    [Dependency] private readonly SpriteSystem _sprite = default!;
    [Dependency] private readonly SharedTransformSystem _transform = default!;

    /// <summary>
    /// Дальше этого (в тайлах) за кадр снаряд не «летит» — значит, его переместили, след не тянем.
    /// </summary>
    private const float MaxJump = 6f;

    private readonly Dictionary<EntityUid, MapCoordinates> _last = new();
    private readonly List<(EntityUid Segment, TimeSpan End, float Lifetime)> _segments = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<RainbowTrailComponent, ComponentStartup>(OnStartup);
        SubscribeLocalEvent<RainbowTrailComponent, AfterAutoHandleStateEvent>(OnHandleState);
        SubscribeLocalEvent<RainbowTrailComponent, ComponentShutdown>(OnShutdown);
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _last.Clear();
        _segments.Clear();
    }

    private void OnStartup(Entity<RainbowTrailComponent> ent, ref ComponentStartup args)
    {
        ApplySprite(ent);
    }

    private void OnHandleState(Entity<RainbowTrailComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        ApplySprite(ent);
    }

    private void OnShutdown(Entity<RainbowTrailComponent> ent, ref ComponentShutdown args)
    {
        _last.Remove(ent);
    }

    /// <summary>
    /// Снаряд рисуется спрайтом обёртки: первый слой переключается на него, остальные скрываются.
    /// </summary>
    private void ApplySprite(Entity<RainbowTrailComponent> ent)
    {
        if (ent.Comp.Sprite is not { } path || !TryComp<SpriteComponent>(ent, out var sprite) ||
            !_resourceCache.TryGetResource<RSIResource>(SpriteSpecifierSerializer.TextureRoot / path, out var rsi))
            return;

        var layers = sprite.AllLayers.Count();
        for (var i = 0; i < layers; i++)
        {
            if (!_sprite.TryGetLayer((ent, sprite), i, out var layer, false))
                continue;

            if (i == 0)
            {
                _sprite.LayerSetRsi(layer, rsi.RSI, ent.Comp.State);
                _sprite.LayerSetVisible(layer, true);
                sprite.LayerSetShader(i, "unshaded");
            }
            else
            {
                _sprite.LayerSetVisible(layer, false);
            }
        }
    }

    public override void FrameUpdate(float frameTime)
    {
        base.FrameUpdate(frameTime);

        var query = EntityQueryEnumerator<RainbowTrailComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var trail, out var xform))
        {
            if (!trail.Trail)
                continue;

            var pos = _transform.GetMapCoordinates(uid, xform);
            if (pos.MapId == MapId.Nullspace)
                continue;

            if (!_last.TryGetValue(uid, out var last) || last.MapId != pos.MapId)
            {
                _last[uid] = pos;
                continue;
            }

            var delta = pos.Position - last.Position;
            var length = delta.Length();
            if (length > MaxJump)
            {
                _last[uid] = pos;
                continue;
            }

            if (length < trail.Step)
                continue;

            // След кладётся кусками ровно по шагу, остаток переходит на следующий кадр.
            var dir = delta / length;
            var angle = new Angle(dir);
            var pieces = (int) (length / trail.Step);
            for (var i = 0; i < pieces; i++)
            {
                var middle = last.Position + dir * (trail.Step * (i + 0.5f));
                SpawnSegment(trail, new MapCoordinates(middle, pos.MapId), angle);
            }

            _last[uid] = new MapCoordinates(last.Position + dir * (trail.Step * pieces), pos.MapId);
        }

        FadeSegments();
    }

    private void SpawnSegment(RainbowTrailComponent trail, MapCoordinates coords, Angle angle)
    {
        var segment = Spawn(trail.Segment, coords, rotation: angle);
        if (TryComp<SpriteComponent>(segment, out var sprite))
        {
            // Свой след обёртки вместо радуги по умолчанию.
            if (trail.TrailSprite is { } path &&
                _resourceCache.TryGetResource<RSIResource>(SpriteSpecifierSerializer.TextureRoot / path, out var rsi))
                _sprite.LayerSetRsi((segment, sprite), 0, rsi.RSI, trail.TrailState);

            // Спрайт следа — ровно тайл в длину: растягиваем до длины шага.
            _sprite.SetScale((segment, sprite), new Vector2(trail.Step, 1f));
        }

        _segments.Add((segment, _timing.CurTime + TimeSpan.FromSeconds(trail.Lifetime), trail.Lifetime));
    }

    private void FadeSegments()
    {
        var now = _timing.CurTime;
        for (var i = _segments.Count - 1; i >= 0; i--)
        {
            var (segment, end, lifetime) = _segments[i];
            var left = (float) (end - now).TotalSeconds;
            if (left <= 0f || Deleted(segment))
            {
                if (!Deleted(segment))
                    QueueDel(segment);
                _segments.RemoveAt(i);
                continue;
            }

            if (TryComp<SpriteComponent>(segment, out var sprite))
                _sprite.SetColor((segment, sprite), Color.White.WithAlpha(Math.Clamp(left / lifetime, 0f, 1f)));
        }
    }
}
