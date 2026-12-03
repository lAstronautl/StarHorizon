using Robust.Shared.Prototypes;

namespace Content.Shared._Horizon.WeaponWrap;

/// <summary>
/// Обёртка (скин) для оружия. Перекрашивает основной слой спрайта оружия шейдером WeaponWrap.
/// </summary>
[Prototype("weaponWrap")]
public sealed partial class WeaponWrapPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <summary>
    /// Название обёртки (для осмотра и названий рулонов).
    /// </summary>
    [DataField(required: true)]
    public LocId Name;

    [DataField]
    public WeaponWrapPattern Pattern = WeaponWrapPattern.Solid;

    /// <summary>
    /// Основной цвет.
    /// </summary>
    [DataField]
    public Color Primary = Color.White;

    /// <summary>
    /// Второй цвет узора. Если не задан — равен основному.
    /// </summary>
    [DataField]
    public Color? Secondary;

    /// <summary>
    /// Третий цвет узора (камуфляж). Если не задан — равен второму.
    /// </summary>
    [DataField]
    public Color? Tertiary;

    /// <summary>
    /// Металлический блеск (усиленные блики).
    /// </summary>
    [DataField]
    public bool Metallic;

    /// <summary>
    /// Насколько сильно обёртка перекрывает исходный спрайт (0..1).
    /// </summary>
    [DataField]
    public float Strength = 0.92f;

    /// <summary>
    /// Высветление корпуса перед наложением цвета. Больше 1 — для очень тёмных спрайтов (оружие АнКо).
    /// </summary>
    [DataField]
    public float Brightness = 1f;

    /// <summary>
    /// Светящийся кант по светлым граням корпуса и редкие точки-диоды — стиль АнКо для обычного оружия.
    /// </summary>
    [DataField]
    public Color? Trim;

    /// <summary>
    /// Цвет диодов и стекла (ярких насыщенных пикселей, например красных огней оружия АнКо).
    /// Если не задан — они перекрашиваются вместе с корпусом.
    /// </summary>
    [DataField]
    public Color? Accent;

    /// <summary>
    /// Цвет, которым тонируются спрайты в руках и на теле (туда параметризованный шейдер не передать).
    /// </summary>
    [DataField]
    public Color? InhandColor;

    public Color SecondaryColor => Secondary ?? Primary;
    public Color TertiaryColor => Tertiary ?? SecondaryColor;
}

public enum WeaponWrapPattern : byte
{
    Solid = 0,
    Camo = 1,
    Stripes = 2,
    Carbon = 3,
    Gradient = 4,
    Hologram = 5,
    Digital = 6,
    Waves = 7,
    Flames = 8,
    Marble = 9,
    Leopard = 10,
    Splatter = 11,
    Hazard = 12,
    Damascus = 13,
    Galaxy = 14,
    Circuit = 15,
    Checker = 16,
    Lava = 17,
    Split = 18,
    Hex = 19,
    Voronoi = 20,
    Ribs = 21,
    Diamond = 22,
    Smoke = 23,
    Scanner = 24,
    Pulse = 25,
    Glitch = 26,
}
