using System.Linq;
using System.Numerics;
using Content.Shared._Horizon.MindustryBridge;
using Robust.Client.GameObjects;

namespace Content.Client._Horizon.MindustryBridge;

/// <summary>
/// Draws rift proxies with the Mindustry sprite they stand in for. The proxy's own layers (a placeholder icon, or a
/// conveyor's sprite that its visualizer keeps updating) are hidden, and one extra layer shows the Mindustry region,
/// turned and shifted the way Mindustry draws the block. Sprites that haven't arrived yet are retried.
/// </summary>
public sealed class MindustryRiftProxyVisualsSystem : EntitySystem
{
    [Dependency] private readonly SpriteSystem _sprite = default!;
    [Dependency] private readonly MindustrySpriteCacheSystem _cache = default!;

    private readonly Dictionary<EntityUid, (string Key, string File, float Rotation, int Layer)> _applied = new();
    private readonly HashSet<EntityUid> _pending = new();
    private float _retry;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MindustryRiftProxyComponent, ComponentStartup>((uid, comp, _) => Apply(uid, comp));
        SubscribeLocalEvent<MindustryRiftProxyComponent, AfterAutoHandleStateEvent>((uid, comp, _) => Apply(uid, comp));
        SubscribeLocalEvent<MindustryRiftProxyComponent, ComponentShutdown>((uid, _, _) =>
        {
            _applied.Remove(uid);
            _pending.Remove(uid);
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        _retry += frameTime;
        if (_retry < 0.5f || _pending.Count == 0)
            return;

        _retry = 0f;
        foreach (var uid in _pending.ToArray())
        {
            if (TryComp<MindustryRiftProxyComponent>(uid, out var comp))
                Apply(uid, comp);
            else
                _pending.Remove(uid);
        }
    }

    /// <summary>
    /// True once the proxy shows its Mindustry sprite.
    /// </summary>
    public bool IsDrawn(EntityUid uid) => _applied.ContainsKey(uid);

    private void Apply(EntityUid uid, MindustryRiftProxyComponent comp)
    {
        if (!TryComp<SpriteComponent>(uid, out var sprite))
            return;

        // Parts of multi-tile blocks only collide; the block's main tile draws the whole sprite.
        if (comp.Kind == "part")
        {
            _sprite.SetVisible((uid, sprite), false);
            _pending.Remove(uid);
            return;
        }

        if (_applied.TryGetValue(uid, out var done) && done.Key == comp.Key && done.File == comp.File && done.Rotation.Equals(comp.Rotation))
            return;

        if (!_cache.TryGetTexture(comp.Key, comp.File, out var texture))
        {
            _pending.Add(uid);
            return;
        }

        var layer = done.Key != null && _applied.ContainsKey(uid) ? done.Layer : -1;
        if (layer < 0)
        {
            for (var i = 0; i < sprite.AllLayers.Count(); i++)
                _sprite.LayerSetVisible((uid, sprite), i, false);
            layer = _sprite.AddTextureLayer((uid, sprite), texture);
        }
        else
        {
            _sprite.LayerSetTexture((uid, sprite), layer, texture);
        }

        _sprite.LayerSetVisible((uid, sprite), layer, true);

        // Mindustry turns blocks counter-clockwise from east; the layer turns on top of the entity's own rotation.
        var rotation = Angle.FromDegrees(comp.Rotation) - Transform(uid).LocalRotation;
        _sprite.LayerSetRotation((uid, sprite), layer, rotation);

        // Even-sized Mindustry blocks are centred on a tile corner.
        var shift = comp.Size % 2 == 0 ? 0.5f : 0f;
        _sprite.LayerSetOffset((uid, sprite), layer, new Vector2(shift, shift));

        _applied[uid] = (comp.Key, comp.File, comp.Rotation, layer);
        _pending.Remove(uid);
    }
}
