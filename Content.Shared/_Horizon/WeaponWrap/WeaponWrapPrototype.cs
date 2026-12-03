using Robust.Shared.Audio;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom.Prototype.Array;
using Robust.Shared.Utility;

namespace Content.Shared._Horizon.WeaponWrap;

/// <summary>
/// Обёртка (скин) для оружия. Перекрашивает основной слой спрайта оружия шейдером WeaponWrap.
/// Может наследоваться от другой обёртки через parent: сначала берутся все поля родителя, потом свои поверх.
/// </summary>
[Prototype("weaponWrap")]
public sealed partial class WeaponWrapPrototype : IPrototype, IInheritingPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    /// <inheritdoc />
    [ParentDataField(typeof(AbstractPrototypeIdArraySerializer<WeaponWrapPrototype>))]
    public string[]? Parents { get; private set; }

    /// <inheritdoc />
    [NeverPushInheritance]
    [AbstractDataField]
    public bool Abstract { get; private set; }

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
    /// Светящийся кант по светлым граням корпуса — стиль АнКо для обычного оружия.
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
    /// Замена цветов исходного спрайта, например серый → чёрный, зелёный → красный.
    /// Работает на всех слоях оружия, в том числе на диодах и свечении. Объём пикселя сохраняется.
    /// Чтобы менялись только эти цвета, а остальное оставалось как есть, задайте strength: 0.
    /// </summary>
    [DataField]
    public Dictionary<WeaponWrapColorSource, Color> Remap = new();

    /// <summary>
    /// Палитровый режим: 4 тона корпуса от тёмного к светлому. Вместе с <see cref="PaletteAccent"/>
    /// каждый пиксель оружия становится ровно одним из 8 цветов, как в ручной перекраске (стиль АнКо).
    /// </summary>
    [DataField]
    public List<Color>? PaletteBody;

    /// <summary>
    /// Палитровый режим: 4 тона диодов, стекла, узора и канта от тёмного к светлому.
    /// </summary>
    [DataField]
    public List<Color>? PaletteAccent;

    /// <summary>
    /// Рисованные спрайты обёртки: прототип оружия → RSI скина (путь от /Textures).
    /// В RSI скина те же имена состояний, что у оружия (base, icon, mag-0, inhand-left…), но может быть только часть.
    /// Состояние, которое есть в скине, рисуется из него; остальные — шейдером. Наследники прототипа берут скин родителя.
    /// </summary>
    [DataField]
    public Dictionary<EntProtoId, ResPath> Sprites = new();

    /// <summary>
    /// Превращение: RSI (путь от /Textures), который заменяет вид любого оружия целиком.
    /// Основной слой рисуется состоянием <see cref="TransformState"/>, остальные слои оружия скрываются;
    /// в руках и на теле берутся одноимённые состояния (inhand-left, wielded-inhand-right, equipped-BACKPACK…).
    /// </summary>
    [DataField]
    public ResPath? TransformSprite;

    [DataField]
    public string TransformState = "icon";

    /// <summary>
    /// Звук выстрела вместо родного звука оружия.
    /// </summary>
    [DataField]
    public SoundSpecifier? ShotSound;

    /// <summary>
    /// Музыка, которая играет по кругу, пока оружие держат двумя руками.
    /// Оружию без двуручного хвата он добавляется вместе с обёрткой.
    /// </summary>
    [DataField]
    public SoundSpecifier? WieldMusic;

    /// <summary>
    /// RSI снарядов (путь от /Textures): пули и прочие снаряды оружия рисуются этим спрайтом.
    /// </summary>
    [DataField]
    public ResPath? ProjectileSprite;

    [DataField]
    public string ProjectileState = "star";

    /// <summary>
    /// Если задан — каждый снаряд берёт случайное состояние из списка (например, конфеты разных цветов).
    /// </summary>
    [DataField]
    public List<string> ProjectileStates = new();

    /// <summary>
    /// RSI и состояние куска следа (путь от /Textures). Null — радуга по умолчанию.
    /// </summary>
    [DataField]
    public ResPath? TrailSprite;

    [DataField]
    public string TrailState = "trail";

    /// <summary>
    /// За снарядами тянется радужный след.
    /// </summary>
    [DataField]
    public bool RainbowTrail;

    /// <summary>
    /// Может ли обёртка выпасть случайной заводской (RandomWeaponWrap). Особые обёртки — только вручную.
    /// </summary>
    [DataField]
    public bool RandomPick = true;

    /// <summary>
    /// Цвет, которым тонируются спрайты в руках и на теле (туда параметризованный шейдер не передать).
    /// </summary>
    [DataField]
    public Color? InhandColor;

    public bool HasPalette => PaletteBody is { Count: >= 4 } && PaletteAccent is { Count: >= 4 };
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
    Scales = 27,
    Chevron = 28,
    Rain = 29,
    Zigzag = 30,
    Ripple = 31,
    Tartan = 32,
    Sparkle = 33,
    Starfall = 34,
    Garland = 35,
    Cosmos = 36,
    BlackHole = 37,
    Confetti = 38,
}

/// <summary>
/// Какие пиксели исходного спрайта заменяет правило <see cref="WeaponWrapPrototype.Remap"/>.
/// </summary>
public enum WeaponWrapColorSource : byte
{
    /// <summary>Ненасыщенные пиксели средней яркости (корпус, металл), кроме контура.</summary>
    Gray,
    /// <summary>Ненасыщенные очень светлые пиксели (белые детали, блики).</summary>
    White,
    Red,
    Yellow,
    /// <summary>Зелёные и салатовые пиксели (диоды, стекло, индикаторы).</summary>
    Green,
    /// <summary>Синие и голубые пиксели.</summary>
    Blue,
}
