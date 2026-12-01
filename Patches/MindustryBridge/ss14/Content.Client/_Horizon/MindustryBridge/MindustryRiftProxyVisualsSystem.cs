using System.Linq;
using System.Numerics;
using Content.Shared._Horizon.MindustryBridge;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;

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

    private readonly Dictionary<EntityUid, (string Id, List<int> Layers)> _applied = new();
    private readonly HashSet<EntityUid> _pending = new();
    private float _retry;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<MindustryRiftProxyComponent, ComponentStartup>((uid, comp, _) => Apply(uid, comp));
        SubscribeLocalEvent<MindustryRiftProxyComponent, AfterAutoHandleStateEvent>((uid, comp, _) => Apply(uid, comp));
        // Visualizers of the entity the proxy is built on (a conveyor's GenericVisualizer) add or show their own layers
        // on every appearance change; hide them again after they ran, so only the Mindustry layers show.
        SubscribeLocalEvent<MindustryRiftProxyComponent, AppearanceChangeEvent>((uid, _, _) => HideOthers(uid),
            after: new[] { typeof(GenericVisualizerSystem) });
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
    /// Hides every layer of a drawn proxy except its Mindustry ones.
    /// </summary>
    private void HideOthers(EntityUid uid)
    {
        if (!_applied.TryGetValue(uid, out var done) || !TryComp<SpriteComponent>(uid, out var sprite))
            return;

        var count = sprite.AllLayers.Count();
        for (var i = 0; i < count; i++)
        {
            if (!done.Layers.Contains(i))
                _sprite.LayerSetVisible((uid, sprite), i, false);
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

        var keys = comp.LayerKeys.Count > 0 ? comp.LayerKeys : new List<string> { comp.Key };
        var files = comp.LayerFiles.Count == keys.Count ? comp.LayerFiles : new List<string> { comp.File };
        var id = $"{string.Join('|', keys)}/{string.Join('|', files)}/{comp.Rotation}";
        if (_applied.TryGetValue(uid, out var done) && done.Id == id)
            return;

        // Wait for every layer, so a block never shows half drawn.
        var textures = new List<Texture>();
        for (var i = 0; i < keys.Count; i++)
        {
            if (!_cache.TryGetTexture(keys[i], files[i], out var texture))
            {
                _pending.Add(uid);
                return;
            }

            textures.Add(texture);
        }

        var layers = done.Layers;
        if (layers == null)
        {
            layers = new List<int>();
        }

        // Mindustry turns blocks counter-clockwise from east; the layers turn on top of the entity's own rotation.
        var rotation = Angle.FromDegrees(comp.Rotation) - Transform(uid).LocalRotation;
        // Even-sized Mindustry blocks are centred on a tile corner.
        var shift = comp.Size % 2 == 0 ? 0.5f : 0f;

        for (var i = 0; i < Math.Max(textures.Count, layers.Count); i++)
        {
            if (i >= textures.Count)
            {
                _sprite.LayerSetVisible((uid, sprite), layers[i], false);
                continue;
            }

            if (i >= layers.Count)
                layers.Add(_sprite.AddTextureLayer((uid, sprite), textures[i]));
            else
                _sprite.LayerSetTexture((uid, sprite), layers[i], textures[i]);

            _sprite.LayerSetVisible((uid, sprite), layers[i], true);
            _sprite.LayerSetRotation((uid, sprite), layers[i], rotation);
            _sprite.LayerSetOffset((uid, sprite), layers[i], new Vector2(shift, shift));
        }

        _applied[uid] = (id, layers);
        HideOthers(uid);
        _pending.Remove(uid);
    }
}
