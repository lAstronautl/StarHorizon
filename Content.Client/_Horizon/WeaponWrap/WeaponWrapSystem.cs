using System.Linq;
using System.Numerics;
using Content.Client.Clothing;
using Content.Client.Items.Systems;
using Content.Client.Weapons.Ranged.Components;
using Content.Shared._Horizon.WeaponWrap;
using Content.Shared.Clothing;
using Content.Shared.Hands;
using Robust.Client.GameObjects;
using Robust.Client.Graphics;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.Manager;

namespace Content.Client._Horizon.WeaponWrap;

/// <summary>
/// Накладывает шейдер обёртки на основной слой оружия (<see cref="GunVisualLayers.Base"/>),
/// а спрайты в руках и на теле тонирует цветом <see cref="WeaponWrapPrototype.InhandColor"/>.
/// </summary>
public sealed class WeaponWrapSystem : SharedWeaponWrapSystem
{
    private static readonly ProtoId<ShaderPrototype> WrapShader = "WeaponWrap";
    private static readonly ProtoId<ShaderPrototype> WrapShaderUnshaded = "WeaponWrapUnshaded";

    [Dependency] private readonly IPrototypeManager _proto = default!;
    [Dependency] private readonly ISerializationManager _serialization = default!;
    [Dependency] private readonly SpriteSystem _sprite = default!;

    public override void Initialize()
    {
        base.Initialize();

        SubscribeLocalEvent<WeaponWrapComponent, ComponentStartup>(OnStartup);
        SubscribeLocalEvent<WeaponWrapComponent, AfterAutoHandleStateEvent>(OnHandleState);
        SubscribeLocalEvent<WeaponWrapComponent, ComponentShutdown>(OnShutdown);

        SubscribeLocalEvent<WeaponWrapItemComponent, ComponentStartup>(OnItemStartup);

        SubscribeLocalEvent<WeaponWrapComponent, GetInhandVisualsEvent>(OnGetInhandVisuals,
            after: [typeof(ItemSystem)]);
        SubscribeLocalEvent<WeaponWrapComponent, GetEquipmentVisualsEvent>(OnGetEquipmentVisuals,
            after: [typeof(ClientClothingSystem)]);
    }

    private void OnStartup(Entity<WeaponWrapComponent> ent, ref ComponentStartup args)
    {
        UpdateSprite(ent);
    }

    /// <summary>
    /// Рулон показывает свой узор на слое "film".
    /// </summary>
    private void OnItemStartup(Entity<WeaponWrapItemComponent> ent, ref ComponentStartup args)
    {
        if (!TryComp<SpriteComponent>(ent, out var sprite) ||
            !_sprite.LayerMapTryGet((ent, sprite), WeaponWrapItemComponent.FilmLayer, out var layer, false) ||
            !_proto.Resolve(ent.Comp.Wrap, out var wrap))
            return;

        sprite.LayerSetShader(layer, CreateShader(wrap));
    }

    private void OnHandleState(Entity<WeaponWrapComponent> ent, ref AfterAutoHandleStateEvent args)
    {
        UpdateSprite(ent);
    }

    private void OnShutdown(Entity<WeaponWrapComponent> ent, ref ComponentShutdown args)
    {
        if (TerminatingOrDeleted(ent))
            return;

        if (!TryComp<SpriteComponent>(ent, out var sprite))
            return;

        if (TryGetWrapLayer((ent, sprite), out var layer))
            sprite.LayerSetShader(layer, (ShaderInstance?) null);

        if (_sprite.LayerMapTryGet((ent, sprite), GunVisualLayers.Mag, out var mag, false))
            sprite.LayerSetShader(mag, (ShaderInstance?) null);

        if (_sprite.LayerMapTryGet((ent, sprite), GunVisualLayers.MagUnshaded, out var magUnshaded, false))
            sprite.LayerSetShader(magUnshaded, SpriteSystem.UnshadedId.Id);
    }

    /// <summary>
    /// Индекс слоя, который перекрашивается: <see cref="GunVisualLayers.Base"/>, иначе самый нижний.
    /// </summary>
    public bool TryGetWrapLayer(Entity<SpriteComponent> ent, out int layer)
    {
        if (_sprite.LayerMapTryGet(ent.AsNullable(), GunVisualLayers.Base, out layer, false))
            return true;

        layer = 0;
        return ent.Comp.AllLayers.Any();
    }

    /// <summary>
    /// Создаёт экземпляр шейдера с параметрами обёртки.
    /// </summary>
    public ShaderInstance CreateShader(WeaponWrapPrototype wrap, bool accentOnly = false, bool unshaded = false)
    {
        var shader = _proto.Index(unshaded ? WrapShaderUnshaded : WrapShader).InstanceUnique();
        shader.SetParameter("primary", ToVec3(wrap.Primary));
        shader.SetParameter("secondary", ToVec3(wrap.SecondaryColor));
        shader.SetParameter("tertiary", ToVec3(wrap.TertiaryColor));
        shader.SetParameter("pattern", (float) wrap.Pattern);
        shader.SetParameter("metallic", wrap.Metallic ? 1f : 0f);
        // accentOnly: корпус не трогаем, меняются только диоды и заменяемые цвета (слои магазина и свечения).
        shader.SetParameter("strength", accentOnly ? 0f : wrap.Strength);
        shader.SetParameter("brightness", wrap.Brightness);
        shader.SetParameter("trim", ToVec3(wrap.Trim ?? Color.White));
        shader.SetParameter("trimMode", wrap.Trim != null && !accentOnly ? 1f : 0f);
        shader.SetParameter("accent", ToVec3(wrap.Accent ?? Color.White));
        shader.SetParameter("accentMode", wrap.Accent != null ? 1f : 0f);
        foreach (var source in Enum.GetValues<WeaponWrapColorSource>())
        {
            var on = wrap.Remap.TryGetValue(source, out var color);
            shader.SetParameter($"remap{source}", new Vector4(color.R, color.G, color.B, on ? 1f : 0f));
        }
        return shader;
    }

    private void UpdateSprite(Entity<WeaponWrapComponent> ent)
    {
        if (!TryComp<SpriteComponent>(ent, out var sprite) || !TryGetWrapLayer((ent, sprite), out var layer))
            return;

        _proto.Resolve(ent.Comp.Wrap, out var wrap);
        sprite.LayerSetShader(layer, wrap == null ? (ShaderInstance?) null : CreateShader(wrap));

        // Слои магазина и свечения: при accent или замене цветов меняются только диоды и заменяемые цвета.
        var extra = wrap != null && (wrap.Accent != null || wrap.Remap.Count > 0) ? wrap : null;
        if (_sprite.LayerMapTryGet((ent, sprite), GunVisualLayers.Mag, out var mag, false))
            sprite.LayerSetShader(mag, extra == null ? (ShaderInstance?) null : CreateShader(extra, accentOnly: true));

        if (_sprite.LayerMapTryGet((ent, sprite), GunVisualLayers.MagUnshaded, out var magUnshaded, false))
        {
            if (extra == null)
                sprite.LayerSetShader(magUnshaded, SpriteSystem.UnshadedId.Id);
            else
                sprite.LayerSetShader(magUnshaded, CreateShader(extra, accentOnly: true, unshaded: true));
        }
    }

    private void OnGetInhandVisuals(Entity<WeaponWrapComponent> ent, ref GetInhandVisualsEvent args)
    {
        TintLayers(ent, args.Layers);
    }

    private void OnGetEquipmentVisuals(Entity<WeaponWrapComponent> ent, ref GetEquipmentVisualsEvent args)
    {
        TintLayers(ent, args.Layers);
    }

    private void TintLayers(Entity<WeaponWrapComponent> ent, List<(string, PrototypeLayerData)> layers)
    {
        if (!_proto.Resolve(ent.Comp.Wrap, out var wrap))
            return;

        var color = wrap.InhandColor ?? wrap.Primary;
        for (var i = 0; i < layers.Count; i++)
        {
            var (key, data) = layers[i];
            // Данные слоёв могут быть общими для всех экземпляров прототипа — не меняем оригинал.
            var copy = _serialization.CreateCopy(data, notNullableOverride: true);
            copy.Color = (copy.Color ?? Color.White) * color;
            layers[i] = (key, copy);
        }
    }

    private static Vector3 ToVec3(Color c) => new(c.R, c.G, c.B);
}
