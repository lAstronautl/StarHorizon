using System.Numerics;
using Content.Shared._Horizon.MindustryBridge;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Prototypes;
using Robust.Shared.Enums;

namespace Content.Client._Horizon.MindustryBridge;

/// <summary>
/// Keeps the latest Mindustry floor and units the server relays for the rift and draws them, with the line
/// between the two worlds, through <see cref="MindustryRiftOverlay"/>.
/// </summary>
public sealed class MindustryRiftOverlaySystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlays = default!;

    public MindustrySceneEvent? Scene { get; private set; }
    public MindustryUnitsEvent? Units { get; private set; }
    public MindustryBeltsEvent? Belts { get; private set; }

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<MindustrySceneEvent>(ev => Scene = ev);
        SubscribeNetworkEvent<MindustryUnitsEvent>(ev => Units = ev);
        SubscribeNetworkEvent<MindustryBeltsEvent>(ev => Belts = ev);
        _overlays.AddOverlay(new MindustryRiftOverlay());
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _overlays.RemoveOverlay<MindustryRiftOverlay>();
    }
}

/// <summary>
/// Below entities: the Mindustry floor of the east half. Above entities: Mindustry units and the glowing line.
/// </summary>
public sealed class MindustryRiftOverlay : Overlay
{
    [Dependency] private readonly IEntityManager _entities = default!;

    private readonly MindustryRiftOverlaySystem _system;
    private readonly MindustrySpriteCacheSystem _cache;
    private readonly SharedTransformSystem _transform;
    private readonly SpriteSystem _sprite;
    [Dependency] private readonly IPrototypeManager _proto = default!;

    /// <summary>
    /// Mindustry draws conveyor items 5 of its 8 world units wide.
    /// </summary>
    private const float ItemSize = 5f / 8f;

    private static readonly Color LineColor = Color.FromHex("#b496ff");

    public override OverlaySpace Space => OverlaySpace.WorldSpaceBelowEntities | OverlaySpace.WorldSpace;

    public MindustryRiftOverlay()
    {
        IoCManager.InjectDependencies(this);
        _system = _entities.System<MindustryRiftOverlaySystem>();
        _cache = _entities.System<MindustrySpriteCacheSystem>();
        _transform = _entities.System<SharedTransformSystem>();
        _sprite = _entities.System<SpriteSystem>();
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        if (_system.Scene is not { } scene || !_entities.TryGetEntity(scene.Rift, out var rift)
            || !_entities.TryGetComponent(rift, out TransformComponent? xform) || xform.MapID != args.MapId)
            return;

        var handle = args.WorldHandle;
        var parentMatrix = _transform.GetWorldMatrix(xform.ParentUid);
        handle.SetTransform(parentMatrix);
        var origin = xform.LocalPosition;

        if (args.Space == OverlaySpace.WorldSpaceBelowEntities)
        {
            foreach (var floor in scene.Floors)
            {
                if (_cache.TryGetTexture(floor.Key, floor.File, out var texture))
                    handle.DrawTextureRect(texture, Box2.CenteredAround(origin + new Vector2(floor.X, floor.Y), Vector2.One));
            }
        }
        else
        {
            // Items on Mindustry conveyors, on top of the conveyor proxies.
            if (_system.Belts is { } belts && belts.Rift == scene.Rift)
            {
                foreach (var item in belts.Items)
                {
                    Texture? texture = null;
                    if (item.Key.Length > 0)
                        _cache.TryGetTexture(item.Key, item.File, out texture);
                    else if (_proto.HasIndex<EntityPrototype>(item.Name))
                        texture = _sprite.GetPrototypeIcon(item.Name).Default;
                    if (texture != null)
                        handle.DrawTextureRect(texture, Box2.CenteredAround(origin + new Vector2(item.X, item.Y), new Vector2(ItemSize, ItemSize)));
                }
            }

            if (_system.Units is { } units && units.Rift == scene.Rift)
            {
                foreach (var unit in units.Units)
                {
                    if (!_cache.TryGetTexture(unit.Key, unit.File, out var texture))
                        continue;

                    // Mindustry sprites are 32 px per tile and face north; Mindustry rotation 0 faces east.
                    var size = new Vector2(texture.Width, texture.Height) / 32f;
                    var box = Box2.CenteredAround(origin + new Vector2(unit.X, unit.Y), size);
                    handle.DrawTextureRect(texture, new Box2Rotated(box, Angle.FromDegrees(unit.Rotation - 90), box.Center));
                }
            }

            // The line along the west edge of the anchor tile.
            var x = origin.X - 0.5f;
            var top = origin.Y + scene.HalfHeight + 0.5f;
            var bottom = origin.Y - scene.HalfHeight - 0.5f;
            handle.DrawRect(new Box2(x - 0.12f, bottom, x + 0.12f, top), LineColor.WithAlpha(0.25f));
            handle.DrawRect(new Box2(x - 0.04f, bottom, x + 0.04f, top), LineColor);
        }

        handle.SetTransform(Matrix3x2.Identity);
    }
}
