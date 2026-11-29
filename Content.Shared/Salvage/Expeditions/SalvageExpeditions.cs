using Content.Shared.Procedural;
using Content.Shared.Salvage.Expeditions.Modifiers;
using Robust.Shared.Audio;
using Robust.Shared.GameStates;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.TypeSerializers.Implementations.Custom;

namespace Content.Shared.Salvage.Expeditions;

/// <summary>В каком состоянии экспедиция планеты.</summary>
[Serializable, NetSerializable]
public enum PlanetExpeditionStatus : byte
{
    /// <summary>Задание выбрано, карты ещё нет: она создастся, когда к планете отправится первый шаттл.</summary>
    Idle,

    /// <summary>Шаттл отправлен, карта экспедиции создаётся.</summary>
    Generating,

    /// <summary>Экспедиция идёт, до закрытия осталось время до <see cref="PlanetExpeditionInfo.EndTime"/>.</summary>
    Active,
}

/// <summary>Одна планета и её экспедиция для консоли экспедиций.</summary>
[Serializable, NetSerializable]
public sealed record PlanetExpeditionInfo(
    NetEntity Planet,
    string Name,
    PlanetExpeditionStatus Status,
    SalvageMissionParams Mission,
    TimeSpan EndTime);

/// <summary>
/// Консоль экспедиций: экспедиция каждой планеты и сколько времени осталось. С консоли на шаттле у планеты можно
/// улететь на её экспедицию (<see cref="SalvageExpeditionFlyMessage"/>).
/// </summary>
[Serializable, NetSerializable]
public sealed class SalvageExpeditionConsoleState : BoundUserInterfaceState
{
    public List<PlanetExpeditionInfo> Planets;

    /// <summary>Планета, рядом с которой стоит шаттл консоли (на её экспедицию можно улететь).</summary>
    public NetEntity? NearPlanet;

    /// <summary>Консоль на шаттле, который может прыгнуть прямо сейчас (не в БСС и не на перезарядке).</summary>
    public bool ShuttleReady;

    /// <summary>Шаттл уже ждёт, пока экспедиция построится, и прыгнет сам.</summary>
    public bool Waiting;

    public SalvageExpeditionConsoleState(List<PlanetExpeditionInfo> planets, NetEntity? nearPlanet = null,
        bool shuttleReady = false, bool waiting = false)
    {
        Planets = planets;
        NearPlanet = nearPlanet;
        ShuttleReady = shuttleReady;
        Waiting = waiting;
    }
}

/// <summary>Лететь шаттлом консоли на экспедицию планеты (запускает её, если она ещё не идёт).</summary>
[Serializable, NetSerializable]
public sealed class SalvageExpeditionFlyMessage(NetEntity planet) : BoundUserInterfaceMessage
{
    public NetEntity Planet = planet;
}

/// <summary>
/// Консоль экспедиций на шаттле: показывает экспедиции планет и отправляет шаттл на экспедицию планеты рядом.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class SalvageExpeditionConsoleComponent : Component
{
    /// <summary>
    /// The sound made when spawning a coordinates disk
    /// </summary>
    [DataField]
    public SoundSpecifier PrintSound = new SoundPathSpecifier("/Audio/Machines/terminal_insert_disc.ogg");

    // Frontier: add error to FTL warning
    /// <summary>
    /// The sound made when an error happens.
    /// </summary>
    [DataField]
    public SoundSpecifier ErrorSound = new SoundPathSpecifier("/Audio/Effects/Cargo/buzz_sigh.ogg");

    /// <summary>
    /// Debug mode: skips FTL proximity checks
    /// </summary>
    [DataField]
    public bool Debug = false;
    // End Frontier: 
}

/// <summary>
/// Added per station to store data on their available salvage missions.
/// </summary>
[RegisterComponent, AutoGenerateComponentPause]
public sealed partial class SalvageExpeditionDataComponent : Component
{
    /// <summary>
    /// Is there an active salvage expedition.
    /// </summary>
    [ViewVariables]
    public bool Claimed => ActiveMission != 0;

    /// <summary>
    /// Are we actively cooling down from the last salvage mission.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField("cooldown")]
    public bool Cooldown = false;

    // Frontier: early expedition finish
    // End Frontier: early expedition finish

    /// <summary>
    /// Nexy time salvage missions are offered.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField("nextOffer", customTypeSerializer:typeof(TimeOffsetSerializer))]
    [AutoPausedField]
    public TimeSpan NextOffer;

    [ViewVariables]
    public readonly Dictionary<ushort, SalvageMissionParams> Missions = new();

    [ViewVariables] public ushort ActiveMission;

    public ushort NextIndex = 1;

    // Frontier: early finish, failure vs. success cooldowns
    /// <summary>
    /// Allow early finish.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField]
    public bool CanFinish = false;

    /// <summary>
    /// The total cooldown time that we had to wait.
    /// </summary>
    [ViewVariables(VVAccess.ReadWrite), DataField]
    public TimeSpan CooldownTime;
    // End Frontier: early finish, failure vs. success cooldowns
}

[Serializable, NetSerializable]
public sealed record SalvageMissionParams
{
    [ViewVariables]
    public ushort Index;

    [ViewVariables(VVAccess.ReadWrite)] public int Seed;

    public string Difficulty = string.Empty;

    [ViewVariables(VVAccess.ReadWrite)] // Frontier
    public SalvageMissionType MissionType; // Frontier

    /// <summary>Horizon: biome forced by the expedition planet the console is next to (null = chosen by seed).</summary>
    [ViewVariables(VVAccess.ReadWrite)]
    public string? Biome;
}

/// <summary>
/// Created from <see cref="SalvageMissionParams"/>. Only needed for data the client also needs for mission
/// display.
/// </summary>
public sealed record SalvageMission(
    int Seed,
    string Dungeon,
    string Faction,
    string Biome,
    string Air,
    float Temperature,
    Color? Color,
    TimeSpan Duration,
    List<string> Modifiers,
    ProtoId<SalvageDifficultyPrototype> Difficulty, // Frontier
    SalvageMissionType MissionType, // Frontier
    string? Weather = null) // StarHorizon: погода (порт с Monolith)
{
    /// <summary>
    /// Seed used for the mission.
    /// </summary>
    public readonly int Seed = Seed;

    /// <summary>
    /// <see cref="SalvageDungeonModPrototype"/> to be used.
    /// </summary>
    public readonly string Dungeon = Dungeon;

    /// <summary>
    /// <see cref="SalvageFactionPrototype"/> to be used.
    /// </summary>
    public readonly string Faction = Faction;

    /// <summary>
    /// Biome to be used for the mission.
    /// </summary>
    public readonly string Biome = Biome;

    /// <summary>
    /// Air mixture to be used for the mission's planet.
    /// </summary>
    public readonly string Air = Air;

    /// <summary>
    /// Temperature of the planet's atmosphere.
    /// </summary>
    public readonly float Temperature = Temperature;

    /// <summary>
    /// Lighting color to be used (AKA outdoor lighting).
    /// </summary>
    public readonly Color? Color = Color;

    /// <summary>
    /// Mission duration.
    /// </summary>
    public TimeSpan Duration = Duration;

    /// <summary>
    /// Modifiers (outside of the above) applied to the mission.
    /// </summary>
    public List<string> Modifiers = Modifiers;

    // Frontier: additional parameters
    /// <summary>
    /// Difficulty rating.
    /// </summary>
    public readonly ProtoId<SalvageDifficultyPrototype> Difficulty = Difficulty;
    /// <summary>
    /// Difficulty rating.
    /// </summary>
    public readonly SalvageMissionType MissionType = MissionType;
    // End Frontier: additional parameters

    /// <summary>
    /// StarHorizon: <see cref="Modifiers.SalvageWeatherMod"/> планеты (null: без погоды, например в вакууме).
    /// </summary>
    public readonly string? Weather = Weather;
}

[Serializable, NetSerializable]
public enum SalvageConsoleUiKey : byte
{
    Expedition,
}
